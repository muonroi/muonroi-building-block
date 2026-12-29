using System.IO.Compression;
using Muonroi.Pdf.Abstractions.Manipulation;
using Muonroi.Pdf.Manipulation;

namespace Muonroi.Pdf.Signing;

/// <summary>
/// Builds one PDF incremental update (ISO 32000-1 §7.5.6): new/revised objects
/// plus a new xref section and trailer appended after the original bytes.
/// Original bytes are never modified, so earlier signatures stay valid.
/// For PDF 1.5+ unencrypted documents the revision's non-stream objects are
/// packed into a compressed object stream and the xref is an xref stream
/// (§7.5.7/§7.5.8); the signature dictionary always stays a plain indirect
/// object because its /ByteRange and /Contents placeholder are patched and
/// hashed in place. Older/encrypted documents keep the plain xref table.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal sealed class PdfIncrementalUpdate
{
    private readonly byte[] _original;
    private readonly Dictionary<int, (int Generation, byte[] Body, bool IsStream, bool KeepPlain)> _objects = new();
    private int _nextId;

    internal PdfDocumentReader Reader { get; }

    private PdfIncrementalUpdate(byte[] original, PdfDocumentReader reader)
    {
        _original = original;
        Reader = reader;
        _nextId = Math.Max(1, reader.MaxObjectNumber + 1);
    }

    internal static PdfIncrementalUpdate Open(byte[] pdf)
    {
        PdfDocumentReader reader = PdfDocumentReader.Open(pdf, new PdfManipulationLimits());
        if (reader.RootRef is null)
            throw new PdfFormatException("SIG-NO-CATALOG", "PDF trailer has no /Root catalog reference.");
        if (reader.StartXref < 0)
            throw new PdfFormatException("SIG-NO-XREF",
                "PDF has no startxref; incremental signing requires a valid cross-reference chain.");
        return new PdfIncrementalUpdate(pdf, reader);
    }

    internal int ReserveId() => _nextId++;

    /// <summary>Sets an object from a parsed value (dictionary/array/etc.).</summary>
    internal void SetObject(int id, PdfValue value) =>
        SetRawObject(id, Reader.GenerationOf(id), PdfObjectWriter.SerializeValue(value));

    /// <summary>Sets an object from a raw dictionary string (e.g. signature dict with placeholder).</summary>
    internal void SetRawObject(int id, string rawDictionary, bool keepPlain = false) =>
        SetRawObject(id, Reader.GenerationOf(id), Encoding.ASCII.GetBytes(rawDictionary), keepPlain);

    internal void SetRawObject(int id, int generation, byte[] body, bool keepPlain = false) =>
        _objects[id] = (generation, body, IsStream: false, keepPlain);

    /// <summary>Sets a stream object; stream bytes are FlateDecode-compressed unless pre-encoded (JPEG).</summary>
    internal void SetStreamObject(int id, string dictPrefix, byte[] streamBytes, bool preEncoded = false)
    {
        byte[] payload = preEncoded ? streamBytes : Compress(streamBytes);
        string dict = preEncoded
            ? $"{dictPrefix} /Length {payload.Length} >>"
            : $"{dictPrefix} /Filter /FlateDecode /Length {payload.Length} >>";
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes(dict + "\nstream\n"));
        ms.Write(payload);
        ms.Write("\nendstream"u8);
        _objects[id] = (Reader.GenerationOf(id), ms.ToArray(), IsStream: true, KeepPlain: true);
    }

    internal void SetAppearanceExtraObjects(IReadOnlyList<AppearanceExtraObject> extras)
    {
        foreach (AppearanceExtraObject extra in extras)
        {
            if (extra.StreamBytes is null)
                SetRawObject(extra.ObjectId, extra.DictPrefix);
            else
                SetStreamObject(extra.ObjectId, extra.DictPrefix, extra.StreamBytes, extra.PreEncoded);
        }
    }

    internal byte[] Build()
    {
        using var ms = new MemoryStream(_original.Length + 64 * 1024);
        ms.Write(_original);
        if (_original.Length == 0 || _original[^1] != (byte)'\n')
            ms.WriteByte((byte)'\n');

        bool compressRevision = !Reader.IsEncrypted && Reader.HeaderVersion >= 1.5;
        var compressed = compressRevision
            ? _objects.Where(kv => !kv.Value.IsStream && !kv.Value.KeepPlain
                                    && kv.Value.Generation == 0)
                      .OrderBy(kv => kv.Key).ToList()
            : [];
        // An object stream only pays for itself with a few dictionary objects.
        if (compressed.Count < 2 || compressed.Sum(kv => kv.Value.Body.Length) < 256)
            compressed = [];
        var compressedIds = compressed.Select(kv => kv.Key).ToHashSet();

        var offsets = new Dictionary<int, (long Offset, int Generation)>();
        foreach ((int id, (int generation, byte[] body, _, _)) in _objects.OrderBy(kv => kv.Key))
        {
            if (compressedIds.Contains(id))
                continue;
            offsets[id] = (ms.Position, generation);
            WritePlainObject(ms, id, generation, body);
        }

        int objStmId = -1;
        if (compressed.Count > 0)
        {
            objStmId = _nextId++;
            offsets[objStmId] = (ms.Position, 0);
            WritePlainObject(ms, objStmId, 0, BuildObjectStream(compressed));
        }

        if (!compressRevision)
        {
            WriteXrefTable(ms, offsets);
            return ms.ToArray();
        }

        // Xref stream (its own entry points at itself).
        int xrefId = _nextId++;
        long xrefPos = ms.Position;
        var entries = new SortedDictionary<int, (int Type, long Field2, long Field3)>();
        foreach ((int id, (long offset, int generation)) in offsets)
            entries[id] = (1, offset, generation);
        for (int i = 0; i < compressed.Count; i++)
            entries[compressed[i].Key] = (2, objStmId, i);
        entries[xrefId] = (1, xrefPos, 0);

        int w2 = BytesNeeded(entries.Values.Max(e => e.Field2));
        int w3 = BytesNeeded(entries.Values.Max(e => e.Field3));
        var index = new List<(int Start, int Count)>();
        using var entryBytes = new MemoryStream();
        foreach ((int id, (int type, long f2, long f3)) in entries)
        {
            if (index.Count == 0 || index[^1].Start + index[^1].Count != id)
                index.Add((id, 1));
            else
                index[^1] = (index[^1].Start, index[^1].Count + 1);
            entryBytes.WriteByte((byte)type);
            WriteBigEndian(entryBytes, f2, w2);
            WriteBigEndian(entryBytes, f3, w3);
        }
        byte[] xrefPayload = Compress(entryBytes.ToArray());

        var trailer = TrailerEntries();
        trailer["Type"] = new PdfName("XRef");
        trailer["W"] = new PdfArray([new PdfNumber(1, "1"),
            new PdfNumber(w2, w2.ToString(CultureInfo.InvariantCulture)),
            new PdfNumber(w3, w3.ToString(CultureInfo.InvariantCulture))]);
        trailer["Index"] = new PdfArray(index.SelectMany(r => new PdfValue[]
        {
            new PdfNumber(r.Start, r.Start.ToString(CultureInfo.InvariantCulture)),
            new PdfNumber(r.Count, r.Count.ToString(CultureInfo.InvariantCulture))
        }).ToList());
        trailer["Filter"] = new PdfName("FlateDecode");
        trailer["Length"] = new PdfNumber(xrefPayload.Length,
            xrefPayload.Length.ToString(CultureInfo.InvariantCulture));

        ms.Write(Encoding.ASCII.GetBytes($"{xrefId} 0 obj\n"));
        ms.Write(PdfObjectWriter.SerializeValue(new PdfDict(trailer)));
        ms.Write("\nstream\n"u8);
        ms.Write(xrefPayload);
        ms.Write("\nendstream\nendobj\n"u8);
        ms.Write(Encoding.ASCII.GetBytes($"startxref\n{xrefPos}\n%%EOF\n"));
        return ms.ToArray();
    }

    private static void WritePlainObject(MemoryStream ms, int id, int generation, byte[] body)
    {
        ms.Write(Encoding.ASCII.GetBytes($"{id} {generation} obj\n"));
        ms.Write(body);
        ms.Write("\nendobj\n"u8);
    }

    private static byte[] BuildObjectStream(
        List<KeyValuePair<int, (int Generation, byte[] Body, bool IsStream, bool KeepPlain)>> objects)
    {
        var header = new StringBuilder();
        using var bodies = new MemoryStream();
        foreach ((int id, (_, byte[] body, _, _)) in objects)
        {
            header.Append(id).Append(' ').Append(bodies.Position).Append(' ');
            bodies.Write(body);
            bodies.WriteByte((byte)'\n');
        }
        byte[] headerBytes = Encoding.ASCII.GetBytes(header.ToString());
        using var raw = new MemoryStream(headerBytes.Length + (int)bodies.Length);
        raw.Write(headerBytes);
        bodies.WriteTo(raw);
        byte[] payload = Compress(raw.ToArray());
        string dict = $"<< /Type /ObjStm /N {objects.Count} /First {headerBytes.Length} " +
                      $"/Filter /FlateDecode /Length {payload.Length} >>";
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes(dict + "\nstream\n"));
        ms.Write(payload);
        ms.Write("\nendstream"u8);
        return ms.ToArray();
    }

    private Dictionary<string, PdfValue> TrailerEntries()
    {
        var trailer = new Dictionary<string, PdfValue>();
        foreach ((string key, PdfValue value) in Reader.Trailer.Entries)
        {
            if (key is "Size" or "Prev" or "XRefStm" or "Type" or "W" or "Index"
                or "Filter" or "Length" or "DecodeParms")
                continue;
            trailer[key] = value;
        }
        trailer["Size"] = new PdfNumber(_nextId, _nextId.ToString(CultureInfo.InvariantCulture));
        trailer["Prev"] = new PdfNumber(Reader.StartXref,
            Reader.StartXref.ToString(CultureInfo.InvariantCulture));
        return trailer;
    }

    private void WriteXrefTable(
        MemoryStream ms, Dictionary<int, (long Offset, int Generation)> offsets)
    {
        long xrefPos = ms.Position;
        var sb = new StringBuilder();
        sb.Append("xref\n");
        var sorted = offsets.Keys.OrderBy(k => k).ToList();
        int i = 0;
        while (i < sorted.Count)
        {
            int start = sorted[i];
            int end = start;
            while (i + 1 < sorted.Count && sorted[i + 1] == end + 1)
            {
                i++;
                end = sorted[i];
            }
            sb.Append(start).Append(' ').Append(end - start + 1).Append('\n');
            for (int id = start; id <= end; id++)
            {
                (long offset, int generation) = offsets[id];
                sb.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(' ')
                  .Append(generation.ToString("D5", CultureInfo.InvariantCulture)).Append(" n \n");
            }
            i++;
        }
        sb.Append("trailer\n");
        sb.Append(Encoding.Latin1.GetString(
            PdfObjectWriter.SerializeValue(new PdfDict(TrailerEntries()))));
        sb.Append("\nstartxref\n").Append(xrefPos).Append("\n%%EOF\n");
        ms.Write(Encoding.Latin1.GetBytes(sb.ToString()));
    }

    private static int BytesNeeded(long value)
    {
        int bytes = 1;
        while (value >= 256) { value >>= 8; bytes++; }
        return bytes;
    }

    private static void WriteBigEndian(MemoryStream ms, long value, int width)
    {
        for (int i = width - 1; i >= 0; i--)
            ms.WriteByte((byte)(value >> (8 * i)));
    }

    internal static byte[] Compress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    // ── Shared dictionary helpers ────────────────────────────────────────────

    internal static PdfDict CloneDict(PdfDict dict) =>
        new(new Dictionary<string, PdfValue>(dict.Entries));

    internal static List<PdfValue> ResolveArray(PdfDocumentReader reader, PdfValue? value) =>
        value is not null && reader.Resolve(value) is PdfArray array
            ? new List<PdfValue>(array.Items)
            : new List<PdfValue>();

    /// <summary>PDF text string as UTF-16BE hex (preserves Vietnamese in /Reason, /Name, …).</summary>
    internal static string TextStringHex(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "<FEFF>";
        byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(text);
        return "<FEFF" + Convert.ToHexString(utf16) + ">";
    }

    internal static string PdfDateString(DateTimeOffset timeUtc) =>
        "D:" + timeUtc.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "Z";
}
