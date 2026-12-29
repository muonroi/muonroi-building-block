// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
using Muonroi.Pdf.Abstractions.Manipulation;

namespace Muonroi.Pdf.Manipulation;

internal static class PdfRedactor
{
    /// <summary>
    /// Operator-level redaction: text-showing operators whose glyphs fall in a
    /// redaction rect have their strings blanked in a rewritten content stream
    /// (so extraction/search no longer sees them), then black boxes are drawn.
    /// Limits: vector graphics/images inside the rect are covered, not removed;
    /// annotations are removed by the caller option; embedded files and
    /// structure-tree text are not scrubbed in v1.
    /// </summary>
    public static void RedactPage(PdfDocumentReader doc, PdfObjectWriter writer,
        PdfPageNode page, PdfDict pageDict, List<PdfRect> rectsTopLeft)
    {
        var (_, height) = doc.PageSize(page);
        var rects = rectsTopLeft.Select(r => new PdfRect(
            r.X, height - r.Y - r.Height, r.Width, r.Height)).ToList();
        byte[] content = ContentStreamParser.PageContent(doc, page);
        var fonts = FontDecoderFactory.ForPage(doc, page);
        var ops = ContentStreamParser.Parse(content);

        FontDecoder? font = null;
        double fontSize = 12, x = 0, y = 0, lineX = 0, leading = 0;
        double Num(PdfValue v) => (v as PdfNumber)?.Value ?? 0;
        bool InRect(double gx, double gy, double advance) => rects.Any(r =>
            gy >= r.Y - fontSize && gy <= r.Y + r.Height &&
            gx + advance >= r.X && gx <= r.X + r.Width);

        var output = new MemoryStream();
        int copiedUntil = 0;
        void CopyUntil(int pos)
        {
            if (pos > copiedUntil) output.Write(content, copiedUntil, pos - copiedUntil);
            copiedUntil = Math.Max(copiedUntil, pos);
        }

        foreach (var op in ops)
        {
            switch (op.Operator)
            {
                case "Tf" when op.Operands.Count >= 2:
                    font = fonts.TryGetValue((op.Operands[0] as PdfName)?.Value ?? "", out var f)
                        ? f : new FontDecoder();
                    fontSize = Num(op.Operands[1]);
                    break;
                case "Tm" when op.Operands.Count >= 6:
                    x = lineX = Num(op.Operands[4]); y = Num(op.Operands[5]);
                    break;
                case "Td" or "TD" when op.Operands.Count >= 2:
                    lineX += Num(op.Operands[0]); y += Num(op.Operands[1]); x = lineX;
                    if (op.Operator == "TD") leading = -Num(op.Operands[1]);
                    break;
                case "TL" when op.Operands.Count >= 1:
                    leading = Num(op.Operands[0]);
                    break;
                case "T*":
                    y -= leading; x = lineX;
                    break;
                case "Tj" or "'" or "\"":
                {
                    if (op.Operator != "Tj") { y -= leading; x = lineX; }
                    if (op.Operands.LastOrDefault() is PdfString s)
                    {
                        font ??= new FontDecoder();
                        double advance = font.Advance(s.Bytes, fontSize);
                        if (InRect(x, y, advance))
                        {
                            CopyUntil(op.Start);
                            output.Write(Encoding.ASCII.GetBytes("() Tj\n"));
                            copiedUntil = op.End;
                        }
                        x += advance;
                    }
                    break;
                }
                case "TJ" when op.Operands.Count >= 1 && op.Operands[0] is PdfArray arr:
                {
                    font ??= new FontDecoder();
                    double totalAdvance = 0;
                    bool hit = false;
                    double cursor = x;
                    foreach (var item in arr.Items)
                    {
                        if (item is PdfString part)
                        {
                            double adv = font.Advance(part.Bytes, fontSize);
                            if (InRect(cursor, y, adv)) hit = true;
                            cursor += adv; totalAdvance += adv;
                        }
                        else if (item is PdfNumber adj)
                        {
                            double shift = -adj.Value / 1000.0 * fontSize;
                            cursor += shift; totalAdvance += shift;
                        }
                    }
                    if (hit)
                    {
                        CopyUntil(op.Start);
                        // Blank every string, keep adjustments for spacing.
                        var sb = new StringBuilder("[");
                        foreach (var item in arr.Items)
                            sb.Append(item is PdfNumber adj
                                ? adj.Raw + " " : "() ");
                        sb.Append("] TJ\n");
                        output.Write(Encoding.ASCII.GetBytes(sb.ToString()));
                        copiedUntil = op.End;
                    }
                    x += totalAdvance;
                    break;
                }
            }
        }
        CopyUntil(content.Length);

        foreach (var r in rects)
        {
            output.Write(Encoding.ASCII.GetBytes(FormattableString.Invariant(
                $"\nq 0 g {r.X:0.###} {r.Y:0.###} {r.Width:0.###} {r.Height:0.###} re f Q\n")));
        }

        byte[] rewritten = output.ToArray();
        var stream = new PdfStream(new PdfDict(new Dictionary<string, PdfValue>
        {
            ["Filter"] = new PdfName("FlateDecode"),
        }), Compress(rewritten));
        pageDict.Entries["Contents"] = new PdfRef(writer.Add(stream), 0);
    }

    internal static byte[] Compress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(data);
        return ms.ToArray();
    }
}

internal static class PdfOverlay
{
    public static void Apply(PdfDocumentReader doc, PdfDocumentReader overlay,
        PdfObjectWriter writer, PdfPageNode page, PdfDict pageDict, PdfOverlayOptions options)
    {
        var source = overlay.Pages[0];
        byte[] content = ContentStreamParser.PageContent(overlay, source);
        var (ow, oh) = overlay.PageSize(source);
        var (_, pageHeight) = doc.PageSize(page);
        var formDict = new PdfDict(new Dictionary<string, PdfValue>
        {
            ["Type"] = new PdfName("XObject"),
            ["Subtype"] = new PdfName("Form"),
            ["BBox"] = new PdfArray([
                new PdfNumber(0, "0"), new PdfNumber(0, "0"),
                new PdfNumber(ow, ow.ToString("0.###", CultureInfo.InvariantCulture)),
                new PdfNumber(oh, oh.ToString("0.###", CultureInfo.InvariantCulture)),
            ]),
            ["Filter"] = new PdfName("FlateDecode"),
        });
        var resources = source.Dict.Get("Resources") ?? source.InheritedResources;
        if (resources is not null)
            formDict.Entries["Resources"] = writer.CopyValue(overlay, resources);
        int formRef = writer.Add(new PdfStream(formDict, PdfRedactor.Compress(content)));

        // Ensure page resources dict (copy-on-write: it may be shared/inherited).
        PdfDict resDict;
        if (pageDict.Get("Resources") is PdfRef resRef &&
            writerObjectsResolve(writer, resRef) is PdfDict existing)
        {
            resDict = new PdfDict(new Dictionary<string, PdfValue>(existing.Entries));
        }
        else if (pageDict.Get("Resources") is PdfDict direct)
        {
            resDict = new PdfDict(new Dictionary<string, PdfValue>(direct.Entries));
        }
        else
        {
            resDict = new PdfDict(new Dictionary<string, PdfValue>());
            if (page.InheritedResources is not null &&
                writer.CopyValue(doc, page.InheritedResources) is PdfDict inherited)
                resDict = new PdfDict(new Dictionary<string, PdfValue>(inherited.Entries));
            else if (page.InheritedResources is PdfRef inheritedRef &&
                     writerObjectsResolve(writer, inheritedRef) is PdfDict inheritedDict)
                resDict = new PdfDict(new Dictionary<string, PdfValue>(inheritedDict.Entries));
        }
        var xobjects = resDict.Get("XObject") switch
        {
            PdfDict d => new PdfDict(new Dictionary<string, PdfValue>(d.Entries)),
            PdfRef r when writerObjectsResolve(writer, r) is PdfDict d =>
                new PdfDict(new Dictionary<string, PdfValue>(d.Entries)),
            _ => new PdfDict(new Dictionary<string, PdfValue>()),
        };
        string name = "MrOverlay0";
        int suffix = 0;
        while (xobjects.Entries.ContainsKey(name)) name = $"MrOverlay{++suffix}";
        xobjects.Entries[name] = new PdfRef(formRef, 0);
        resDict.Entries["XObject"] = xobjects;
        pageDict.Entries["Resources"] = resDict;

        double yBottom = pageHeight - options.Y - oh * options.Scale;
        string stamp = FormattableString.Invariant(
            $"\nq {options.Scale:0.####} 0 0 {options.Scale:0.####} {options.X:0.###} {yBottom:0.###} cm /{name} Do Q\n");
        var stampStream = new PdfStream(new PdfDict(new Dictionary<string, PdfValue>
        {
            ["Filter"] = new PdfName("FlateDecode"),
        }), PdfRedactor.Compress(Encoding.ASCII.GetBytes(stamp)));
        int stampRef = writer.Add(stampStream);
        var contents = new List<PdfValue>();
        if (pageDict.Get("Contents") is { } existingContents)
        {
            if (existingContents is PdfArray arr) contents.AddRange(arr.Items);
            else contents.Add(existingContents);
        }
        contents.Add(new PdfRef(stampRef, 0));
        pageDict.Entries["Contents"] = new PdfArray(contents);
    }

    // Writer objects are private; resolve via a tiny accessor added below.
    private static PdfValue? writerObjectsResolve(PdfObjectWriter writer, PdfRef r) =>
        writer.TryGet(r.Number, out var v) ? v : null;
}
