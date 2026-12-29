using System.IO.Compression;
using Muonroi.Pdf.Abstractions.Manipulation;
using Muonroi.Pdf.Manipulation;

namespace Muonroi.Pdf.Signing;

/// <summary>
/// Builds one PDF incremental update (ISO 32000-1 §7.5.6): new/revised objects
/// plus a new xref section and trailer appended after the original bytes.
/// Original bytes are never modified, so earlier signatures stay valid.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal sealed class PdfIncrementalUpdate
{
    private readonly byte[] _original;
    private readonly Dictionary<int, (int Generation, byte[] Body)> _objects = new();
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
    internal void SetRawObject(int id, string rawDictionary) =>
        SetRawObject(id, Reader.GenerationOf(id), Encoding.ASCII.GetBytes(rawDictionary));

    internal void SetRawObject(int id, int generation, byte[] body) =>
        _objects[id] = (generation, body);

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
        SetRawObject(id, Reader.GenerationOf(id), ms.ToArray());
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

        var offsets = new Dictionary<int, (long Offset, int Generation)>();
        foreach ((int id, (int generation, byte[] body)) in _objects.OrderBy(kv => kv.Key))
        {
            offsets[id] = (ms.Position, generation);
            ms.Write(Encoding.ASCII.GetBytes($"{id} {generation} obj\n"));
            ms.Write(body);
            ms.Write("\nendobj\n"u8);
        }

        long xrefPos = ms.Position;
        var sb = new StringBuilder();
        sb.Append("xref\n");
        // Contiguous subsections.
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

        var trailer = new Dictionary<string, PdfValue>();
        foreach ((string key, PdfValue value) in Reader.Trailer.Entries)
        {
            if (key is "Size" or "Prev" or "XRefStm")
                continue;
            trailer[key] = value;
        }
        trailer["Size"] = new PdfNumber(_nextId, _nextId.ToString(CultureInfo.InvariantCulture));
        trailer["Prev"] = new PdfNumber(Reader.StartXref,
            Reader.StartXref.ToString(CultureInfo.InvariantCulture));
        sb.Append("trailer\n");
        sb.Append(Encoding.Latin1.GetString(
            PdfObjectWriter.SerializeValue(new PdfDict(trailer))));
        sb.Append("\nstartxref\n").Append(xrefPos).Append("\n%%EOF\n");
        ms.Write(Encoding.Latin1.GetBytes(sb.ToString()));
        return ms.ToArray();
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
