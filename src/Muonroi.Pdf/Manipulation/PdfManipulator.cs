// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
#pragma warning disable CS1591
using Muonroi.Pdf.Abstractions.Exceptions;
using Muonroi.Pdf.Abstractions.Manipulation;

namespace Muonroi.Pdf.Manipulation;

/// <summary>
/// Existing-PDF manipulation: inspect, merge, split, extract pages/text,
/// redact and overlay. Pure-managed; encrypted input is rejected in v1.
/// </summary>
public static class PdfManipulator
{
    private static PdfManipulationLimits Limits(PdfManipulationLimits? limits) => limits ?? new();

    public static PdfDocumentInfo Inspect(byte[] pdf, PdfManipulationLimits? limits = null)
    {
        var (encrypted, reader) = PdfDocumentReader.TryOpenForInspect(pdf, Limits(limits));
        if (encrypted || reader is null)
            return new PdfDocumentInfo(0, [], true, null, null, null, null);
        var pages = reader.Pages.Select((p, i) =>
        {
            var (w, h) = reader.PageSize(p);
            return new PdfPageInfo(i, w, h, p.InheritedRotate);
        }).ToList();
        string? Info(string key) =>
            reader.Info?.Get(key) is { } v && reader.Resolve(v) is PdfString s
                ? PdfDocumentReader.DecodePdfTextString(s.Bytes) : null;
        string? title = Info("Title") ?? XmpTitle(reader);
        return new PdfDocumentInfo(pages.Count, pages, false, title,
            Info("Author"), Info("Creator"), Info("Producer"));
    }

    private static string? XmpTitle(PdfDocumentReader reader)
    {
        try
        {
            if (reader.Catalog.Get("Metadata") is { } m &&
                reader.Resolve(m) is PdfStream stream)
            {
                string xmp = Encoding.UTF8.GetString(reader.DecodeStream(stream));
                var match = System.Text.RegularExpressions.Regex.Match(xmp,
                    @"<dc:title>.*?<rdf:li[^>]*>([^<]+)</rdf:li>",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
                if (match.Success) return System.Net.WebUtility.HtmlDecode(match.Groups[1].Value);
            }
        }
        catch (PdfFormatException) { /* metadata is best-effort */ }
        return null;
    }

    public static Task<byte[]> MergeAsync(IReadOnlyList<byte[]> pdfs,
        PdfManipulationLimits? limits = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pdfs.Count == 0)
            throw new PdfFormatException("manipulation.merge-empty", "Merge requires at least one input PDF.");
        var docs = pdfs.Select(p => PdfDocumentReader.Open(p, Limits(limits))).ToList();
        var selection = docs.SelectMany(d => d.Pages.Select(p => (d, p))).ToList();
        return Task.FromResult(BuildDocument(selection, docs[0]));
    }

    public static Task<byte[]> ExtractPagesAsync(byte[] pdf, IReadOnlyList<int> pageIndexes,
        PdfManipulationLimits? limits = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var doc = PdfDocumentReader.Open(pdf, Limits(limits));
        var selection = pageIndexes.Select(i => (doc, PageAt(doc, i))).ToList();
        return Task.FromResult(BuildDocument(selection, doc));
    }

    /// <summary>Split into one PDF per range (1-based inclusive).</summary>
    public static Task<IReadOnlyList<byte[]>> SplitAsync(byte[] pdf, IReadOnlyList<PdfPageRange> ranges,
        PdfManipulationLimits? limits = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var doc = PdfDocumentReader.Open(pdf, Limits(limits));
        var results = new List<byte[]>();
        foreach (var range in ranges)
        {
            int from = Math.Max(1, range.FromPage);
            int to = Math.Min(doc.Pages.Count, range.ToPage);
            if (from > to)
                throw new PdfFormatException("manipulation.range",
                    $"Page range {range.FromPage}-{range.ToPage} is outside 1-{doc.Pages.Count}.");
            var selection = Enumerable.Range(from - 1, to - from + 1)
                .Select(i => (doc, doc.Pages[i])).ToList();
            results.Add(BuildDocument(selection, doc));
        }
        return Task.FromResult<IReadOnlyList<byte[]>>(results);
    }

    public static Task<IReadOnlyList<string>> ExtractTextAsync(byte[] pdf,
        PdfManipulationLimits? limits = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var doc = PdfDocumentReader.Open(pdf, Limits(limits));
        var texts = doc.Pages.Select(p => PdfTextExtractor.Extract(doc, p)).ToList();
        return Task.FromResult<IReadOnlyList<string>>(texts);
    }

    public static Task<byte[]> RedactAsync(byte[] pdf, IReadOnlyList<PdfRedactionRegion> regions,
        PdfRedactOptions? options = null, PdfManipulationLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new PdfRedactOptions();
        var doc = PdfDocumentReader.Open(pdf, Limits(limits));
        var byPage = regions.GroupBy(r => r.PageIndex)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Rect).ToList());
        foreach (int idx in byPage.Keys) PageAt(doc, idx);
        var selection = doc.Pages.Select(p => (doc, p)).ToList();
        return Task.FromResult(BuildDocument(selection, doc, (writer, page, pageDict) =>
        {
            int idx = doc.Pages.ToList().IndexOf(page);
            if (!byPage.TryGetValue(idx, out var rects)) return;
            PdfRedactor.RedactPage(doc, writer, page, pageDict, rects);
            if (options.RemoveAnnotationsOnRedactedPages)
                pageDict.Entries.Remove("Annots");
        }, scrubMetadata: options.ScrubMetadata));
    }

    /// <summary>Stamp the first page of <paramref name="overlayPdf"/> onto target pages.</summary>
    public static Task<byte[]> OverlayAsync(byte[] pdf, byte[] overlayPdf,
        PdfOverlayOptions? options = null, PdfManipulationLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new PdfOverlayOptions();
        var doc = PdfDocumentReader.Open(pdf, Limits(limits));
        var overlay = PdfDocumentReader.Open(overlayPdf, Limits(limits));
        if (overlay.Pages.Count == 0)
            throw new PdfFormatException("manipulation.overlay-empty", "Overlay PDF has no pages.");
        var targets = options.TargetPageIndexes is { } list
            ? new HashSet<int>(list) : null;
        var selection = doc.Pages.Select(p => (doc, p)).ToList();
        return Task.FromResult(BuildDocument(selection, doc, (writer, page, pageDict) =>
        {
            int idx = doc.Pages.ToList().IndexOf(page);
            if (targets is not null && !targets.Contains(idx)) return;
            PdfOverlay.Apply(doc, overlay, writer, page, pageDict, options);
        }));
    }

    private static PdfPageNode PageAt(PdfDocumentReader doc, int index) =>
        index >= 0 && index < doc.Pages.Count ? doc.Pages[index]
        : throw new PdfFormatException("manipulation.page-index",
            $"Page index {index} is outside 0-{doc.Pages.Count - 1}.");

    internal static byte[] BuildDocument(
        List<(PdfDocumentReader Doc, PdfPageNode Page)> selection,
        PdfDocumentReader infoSource,
        Action<PdfObjectWriter, PdfPageNode, PdfDict>? customizePage = null,
        bool scrubMetadata = false)
    {
        if (selection.Count == 0)
            throw new PdfFormatException("manipulation.no-pages", "No pages selected.");
        var writer = new PdfObjectWriter();
        int pagesRef = writer.Reserve();
        var pageRefs = new List<int>();
        foreach (var (doc, page) in selection)
        {
            var copied = writer.CopyValue(doc, new PdfDict(
                new Dictionary<string, PdfValue>(page.Dict.Entries)), skipKeys: ["Parent"])
                as PdfDict ?? throw new PdfFormatException("manipulation.page", "Page is not a dictionary.");
            copied.Entries["Type"] = new PdfName("Page");
            copied.Entries["Parent"] = new PdfRef(pagesRef, 0);
            if (!copied.Entries.ContainsKey("MediaBox") && page.InheritedMediaBox is { } mb)
                copied.Entries["MediaBox"] = BoxArray(mb);
            if (!copied.Entries.ContainsKey("CropBox") && page.InheritedCropBox is { } cb)
                copied.Entries["CropBox"] = BoxArray(cb);
            if (!copied.Entries.ContainsKey("Resources") && page.InheritedResources is { } res)
                copied.Entries["Resources"] = writer.CopyValue(doc, res);
            if (!copied.Entries.ContainsKey("Rotate") && page.InheritedRotate != 0)
                copied.Entries["Rotate"] = new PdfNumber(page.InheritedRotate,
                    page.InheritedRotate.ToString(CultureInfo.InvariantCulture));
            customizePage?.Invoke(writer, page, copied);
            pageRefs.Add(writer.Add(copied));
        }
        writer.Set(pagesRef, new PdfDict(new Dictionary<string, PdfValue>
        {
            ["Type"] = new PdfName("Pages"),
            ["Kids"] = new PdfArray(pageRefs.Select(r => (PdfValue)new PdfRef(r, 0)).ToList()),
            ["Count"] = new PdfNumber(pageRefs.Count, pageRefs.Count.ToString(CultureInfo.InvariantCulture)),
        }));
        var catalog = new PdfDict(new Dictionary<string, PdfValue>
        {
            ["Type"] = new PdfName("Catalog"),
            ["Pages"] = new PdfRef(pagesRef, 0),
        });
        if (!scrubMetadata && infoSource.Catalog.Get("Metadata") is { } metadata)
            catalog.Entries["Metadata"] = writer.CopyValue(infoSource, metadata);
        int catalogRef = writer.Add(catalog);
        int? infoRef = null;
        if (!scrubMetadata && infoSource.Info is { } info)
            infoRef = writer.Add(writer.CopyValue(infoSource, info));
        return writer.Serialize(catalogRef, infoRef);
    }

    private static PdfArray BoxArray(double[] box) => new(box
        .Select(v => (PdfValue)new PdfNumber(v, v.ToString("0.###", CultureInfo.InvariantCulture)))
        .ToList());
}

/// <summary>Allocates new object numbers and deep-copies reachable object graphs.</summary>
internal sealed class PdfObjectWriter
{
    private readonly Dictionary<int, PdfValue> _objects = new();
    private readonly Dictionary<(PdfDocumentReader, int), int> _copied = new();
    private int _next = 1;

    public int Reserve() => _next++;
    public int Add(PdfValue value)
    {
        int id = _next++;
        _objects[id] = value;
        return id;
    }
    public void Set(int id, PdfValue value) => _objects[id] = value;
    public bool TryGet(int id, out PdfValue value) => _objects.TryGetValue(id, out value!);

    public PdfValue CopyValue(PdfDocumentReader source, PdfValue value, string[]? skipKeys = null)
    {
        switch (value)
        {
            case PdfRef r:
                if (_copied.TryGetValue((source, r.Number), out int existing))
                    return new PdfRef(existing, 0);
                int id = Reserve();
                _copied[(source, r.Number)] = id;
                _objects[id] = CopyValue(source, source.GetObject(r.Number));
                return new PdfRef(id, 0);
            case PdfDict d:
                return new PdfDict(d.Entries
                    .Where(kv => skipKeys is null || !skipKeys.Contains(kv.Key))
                    .ToDictionary(kv => kv.Key, kv => CopyValue(source, kv.Value)));
            case PdfStream s:
                return new PdfStream(
                    (PdfDict)CopyValue(source, s.Dict, skipKeys), s.RawData);
            case PdfArray a:
                return new PdfArray(a.Items.Select(i => CopyValue(source, i)).ToList());
            default:
                return value;
        }
    }

    public byte[] Serialize(int catalogRef, int? infoRef)
    {
        using var ms = new MemoryStream();
        void Write(string s) => ms.Write(Encoding.Latin1.GetBytes(s));
        Write("%PDF-1.7\n%\xE2\xE3\xCF\xD3\n");
        var offsets = new Dictionary<int, long>();
        foreach (int id in _objects.Keys.OrderBy(k => k))
        {
            offsets[id] = ms.Position;
            Write($"{id} 0 obj\n");
            WriteValue(ms, _objects[id]);
            Write("\nendobj\n");
        }
        long xrefPos = ms.Position;
        int size = _next;
        Write($"xref\n0 {size}\n");
        Write("0000000000 65535 f \n");
        for (int i = 1; i < size; i++)
            Write(offsets.TryGetValue(i, out long off)
                ? $"{off:D10} 00000 n \n" : "0000000000 65535 f \n");
        Write($"trailer\n<< /Size {size} /Root {catalogRef} 0 R");
        if (infoRef is { } ir) Write($" /Info {ir} 0 R");
        Write($" >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return ms.ToArray();
    }

    private static void WriteValue(Stream stream, PdfValue value)
    {
        void W(string s) => stream.Write(Encoding.Latin1.GetBytes(s));
        switch (value)
        {
            case PdfNull: W("null"); break;
            case PdfBool b: W(b.Value ? "true" : "false"); break;
            case PdfNumber n: W(n.Raw); break;
            case PdfName n: W("/" + EscapeName(n.Value)); break;
            case PdfString s when s.Hex:
                W("<" + Convert.ToHexString(s.Bytes) + ">");
                break;
            case PdfString s:
                W("(");
                foreach (byte b in s.Bytes)
                {
                    if (b is (byte)'(' or (byte)')' or (byte)'\\') stream.WriteByte((byte)'\\');
                    stream.WriteByte(b);
                }
                W(")");
                break;
            case PdfRef r: W($"{r.Number} {r.Generation} R"); break;
            case PdfArray a:
                W("[");
                foreach (var item in a.Items) { WriteValue(stream, item); W(" "); }
                W("]");
                break;
            case PdfDict d:
                W("<<");
                foreach (var (k, v) in d.Entries)
                {
                    W($" /{EscapeName(k)} ");
                    WriteValue(stream, v);
                }
                W(" >>");
                break;
            case PdfStream s:
                var dict = new PdfDict(new Dictionary<string, PdfValue>(s.Dict.Entries)
                {
                    ["Length"] = new PdfNumber(s.RawData.Length,
                        s.RawData.Length.ToString(CultureInfo.InvariantCulture)),
                });
                WriteValue(stream, dict);
                W("\nstream\n");
                stream.Write(s.RawData);
                W("\nendstream");
                break;
        }
    }

    private static string EscapeName(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name)
        {
            if (c is <= ' ' or '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%' or '#')
                sb.Append('#').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.ToString();
    }
}
