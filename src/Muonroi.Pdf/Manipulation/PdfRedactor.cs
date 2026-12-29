// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
using Muonroi.Pdf.Abstractions.Manipulation;

namespace Muonroi.Pdf.Manipulation;

internal static class PdfRedactor
{
    /// <summary>
    /// Operator-level redaction. On a redacted page:
    /// - text-showing operators whose glyphs fall in a redaction rect have
    ///   their strings blanked (extraction/search no longer sees them);
    /// - vector painting operators (fill/stroke) whose path bounding box
    ///   intersects a rect are removed from the content stream;
    /// - image/form XObject <c>Do</c> operators and inline images whose
    ///   placed bounding box intersects a rect are removed, and XObject
    ///   resources that become unused on the page are unreferenced so their
    ///   stream data is not copied into the output;
    /// - direct shading (<c>sh</c>) intersecting the clip region is removed;
    /// - /ActualText, /Alt and /E marked-content entries are stripped;
    /// then black boxes are drawn over the rects.
    /// Limits: a form XObject is removed whole when its box intersects (its
    /// inner content is not edited); text/vector content inside form
    /// XObjects, Type3 glyphs and tiling patterns that do not intersect as a
    /// whole is not scrubbed; a clipping path that also paints is kept as a
    /// clip-only path (geometry retained) so later content stays clipped;
    /// annotations are removed by the caller option; embedded files and
    /// structure-tree text are handled by the caller's metadata scrubbing.
    /// Page rotation and CropBox origin are not taken into account (rects are
    /// in unrotated page space, as documented on PdfRect).
    /// </summary>
    public static void RedactPage(PdfDocumentReader doc, PdfObjectWriter writer,
        PdfPageNode page, PdfDict pageDict, List<PdfRect> rectsTopLeft)
    {
        var (pageWidth, height) = doc.PageSize(page);
        var rects = rectsTopLeft.Select(r => new PdfRect(
            r.X, height - r.Y - r.Height, r.Width, r.Height)).ToList();
        byte[] content = ContentStreamParser.PageContent(doc, page);
        var fonts = FontDecoderFactory.ForPage(doc, page);
        var ops = ContentStreamParser.Parse(content);
        var xobjects = XObjectInfo(doc, page);

        var edits = new List<(int Start, int End, byte[]? Replacement)>();
        void Remove(ContentOp op) => edits.Add((op.Start, op.End, null));
        void Replace(ContentOp op, string text) =>
            edits.Add((op.Start, op.End, Encoding.ASCII.GetBytes(text)));

        FontDecoder? font = null;
        double fontSize = 12, x = 0, y = 0, lineX = 0, leading = 0;
        double Num(PdfValue v) => (v as PdfNumber)?.Value ?? 0;

        // Graphics state: CTM, clip bbox (device space), line width.
        var ctm = Matrix.Identity;
        var clip = new BBox(0, 0, pageWidth, height);
        double lineWidth = 1;
        var stateStack = new Stack<(Matrix Ctm, BBox Clip, double LineWidth)>();
        var pathPoints = new List<(double X, double Y)>();
        var pathOps = new List<ContentOp>();
        bool pendingClip = false;
        double currentX = 0, currentY = 0;
        var removedXObjects = new HashSet<string>();
        var usedXObjects = new Dictionary<string, int>();
        foreach (var op in ops)
            if (op.Operator == "Do" && op.Operands.FirstOrDefault() is PdfName n)
                usedXObjects[n.Value] = usedXObjects.GetValueOrDefault(n.Value) + 1;

        bool Intersects(BBox box) => rects.Any(r =>
            box.MaxX >= r.X && box.MinX <= r.X + r.Width &&
            box.MaxY >= r.Y && box.MinY <= r.Y + r.Height);

        bool InRect(double gx, double gy, double advance)
        {
            var (dx, dy) = ctm.Apply(gx, gy);
            double scaledAdvance = advance * Math.Max(Math.Abs(ctm.A), Math.Abs(ctm.B));
            return rects.Any(r =>
                dy >= r.Y - fontSize && dy <= r.Y + r.Height &&
                dx + scaledAdvance >= r.X && dx <= r.X + r.Width);
        }

        BBox PathBBox(double expand)
        {
            var box = BBox.FromPoints(pathPoints);
            return box.Expand(expand);
        }

        foreach (var op in ops)
        {
            switch (op.Operator)
            {
                case "q":
                    stateStack.Push((ctm, clip, lineWidth));
                    break;
                case "Q":
                    if (stateStack.Count > 0) (ctm, clip, lineWidth) = stateStack.Pop();
                    break;
                case "cm" when op.Operands.Count >= 6:
                    ctm = Matrix.Compose(ctm, new Matrix(
                        Num(op.Operands[0]), Num(op.Operands[1]), Num(op.Operands[2]),
                        Num(op.Operands[3]), Num(op.Operands[4]), Num(op.Operands[5])));
                    break;
                case "w" when op.Operands.Count >= 1:
                    lineWidth = Num(op.Operands[0]);
                    break;
                case "m" or "l" when op.Operands.Count >= 2:
                    currentX = Num(op.Operands[0]); currentY = Num(op.Operands[1]);
                    pathPoints.Add(ctm.Apply(currentX, currentY));
                    pathOps.Add(op);
                    break;
                case "c" when op.Operands.Count >= 6:
                    for (int i = 0; i < 6; i += 2)
                        pathPoints.Add(ctm.Apply(Num(op.Operands[i]), Num(op.Operands[i + 1])));
                    currentX = Num(op.Operands[4]); currentY = Num(op.Operands[5]);
                    pathOps.Add(op);
                    break;
                case "v" or "y" when op.Operands.Count >= 4:
                    pathPoints.Add(ctm.Apply(currentX, currentY));
                    for (int i = 0; i < 4; i += 2)
                        pathPoints.Add(ctm.Apply(Num(op.Operands[i]), Num(op.Operands[i + 1])));
                    currentX = Num(op.Operands[2]); currentY = Num(op.Operands[3]);
                    pathOps.Add(op);
                    break;
                case "re" when op.Operands.Count >= 4:
                {
                    double rx = Num(op.Operands[0]), ry = Num(op.Operands[1]);
                    double rw = Num(op.Operands[2]), rh = Num(op.Operands[3]);
                    pathPoints.Add(ctm.Apply(rx, ry));
                    pathPoints.Add(ctm.Apply(rx + rw, ry));
                    pathPoints.Add(ctm.Apply(rx, ry + rh));
                    pathPoints.Add(ctm.Apply(rx + rw, ry + rh));
                    pathOps.Add(op);
                    break;
                }
                case "h":
                    pathOps.Add(op);
                    break;
                case "W" or "W*":
                    pendingClip = true;
                    break;
                case "S" or "s" or "f" or "F" or "f*" or "B" or "B*" or "b" or "b*" or "n":
                {
                    bool strokes = op.Operator is "S" or "s" or "B" or "B*" or "b" or "b*";
                    double expand = strokes
                        ? lineWidth / 2 * Math.Max(Math.Abs(ctm.A), Math.Abs(ctm.D)) + 0.5
                        : 0;
                    if (op.Operator != "n" && pathPoints.Count > 0 &&
                        Intersects(PathBBox(expand)))
                    {
                        if (pendingClip)
                        {
                            // Keep the path as clip-only so later content
                            // remains clipped; drop just the painting.
                            Replace(op, "n");
                        }
                        else
                        {
                            foreach (var pathOp in pathOps) Remove(pathOp);
                            Remove(op);
                        }
                    }
                    if (pendingClip && pathPoints.Count > 0)
                        clip = clip.Intersect(PathBBox(0));
                    pendingClip = false;
                    pathPoints.Clear();
                    pathOps.Clear();
                    break;
                }
                case "Do" when op.Operands.FirstOrDefault() is PdfName name:
                {
                    var box = PlacedBBox(ctm, xobjects.GetValueOrDefault(name.Value));
                    if (Intersects(box))
                    {
                        Remove(op);
                        removedXObjects.Add(name.Value);
                        usedXObjects[name.Value]--;
                    }
                    break;
                }
                case "BI":
                    if (Intersects(PlacedBBox(ctm, null))) Remove(op);
                    break;
                case "sh":
                    if (Intersects(clip)) Remove(op);
                    break;
                case "BDC" when op.Operands.Count >= 2 && op.Operands[1] is PdfDict props &&
                                props.Entries.Keys.Any(k => k is "ActualText" or "Alt" or "E"):
                {
                    var kept = props.Entries
                        .Where(kv => kv.Key is not ("ActualText" or "Alt" or "E"))
                        .ToList();
                    if (kept.All(kv => !ContainsRef(kv.Value)) &&
                        op.Operands[0] is PdfName tag)
                    {
                        Replace(op, kept.Count == 0
                            ? $"/{tag.Value} BMC"
                            : $"/{tag.Value} <<{string.Concat(kept.Select(kv =>
                                $" /{kv.Key} {SerializeValue(kv.Value)}"))} >> BDC");
                    }
                    break;
                }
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
                            Replace(op, "() Tj");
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
                        var sb = new StringBuilder("[");
                        foreach (var item in arr.Items)
                            sb.Append(item is PdfNumber adj ? adj.Raw + " " : "() ");
                        sb.Append("] TJ");
                        Replace(op, sb.ToString());
                    }
                    x += totalAdvance;
                    break;
                }
            }
        }

        var output = new MemoryStream();
        int copiedUntil = 0;
        foreach (var (start, end, replacement) in edits.OrderBy(e => e.Start))
        {
            if (start < copiedUntil) continue; // overlapping edit; first wins
            output.Write(content, copiedUntil, start - copiedUntil);
            if (replacement is not null) output.Write(replacement);
            output.WriteByte((byte)'\n');
            copiedUntil = end;
        }
        output.Write(content, copiedUntil, content.Length - copiedUntil);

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

        // Unreference XObjects whose every use on this page was removed, so
        // their stream data is garbage-collected out of the output instead
        // of remaining extractable. Copy-on-write: resources may be shared
        // with other pages.
        var unused = removedXObjects.Where(n => usedXObjects.GetValueOrDefault(n) <= 0).ToList();
        if (unused.Count > 0)
            PruneXObjectResources(writer, page, pageDict, unused);
    }

    private static void PruneXObjectResources(PdfObjectWriter writer, PdfPageNode page,
        PdfDict pageDict, List<string> unused)
    {
        PdfDict? ResolveCopied(PdfValue? value)
        {
            int guard = 0;
            while (value is PdfRef r)
            {
                if (++guard > 64 || !writer.TryGet(r.Number, out var next)) return null;
                value = next;
            }
            return value as PdfDict;
        }
        var resources = ResolveCopied(pageDict.Get("Resources"));
        if (resources is null) return;
        var xobjects = ResolveCopied(resources.Get("XObject"));
        if (xobjects is null) return;
        var newXObjects = new PdfDict(new Dictionary<string, PdfValue>(xobjects.Entries));
        foreach (string name in unused) newXObjects.Entries.Remove(name);
        var newResources = new PdfDict(new Dictionary<string, PdfValue>(resources.Entries));
        newResources.Entries["XObject"] = newXObjects;
        pageDict.Entries["Resources"] = newResources;
        _ = page;
    }

    private readonly record struct Matrix(double A, double B, double C, double D, double E, double F)
    {
        public static Matrix Identity => new(1, 0, 0, 1, 0, 0);
        public (double X, double Y) Apply(double x, double y) =>
            (A * x + C * y + E, B * x + D * y + F);
        /// <summary>outer ∘ inner (inner applied first).</summary>
        public static Matrix Compose(Matrix outer, Matrix inner) => new(
            outer.A * inner.A + outer.C * inner.B,
            outer.B * inner.A + outer.D * inner.B,
            outer.A * inner.C + outer.C * inner.D,
            outer.B * inner.C + outer.D * inner.D,
            outer.A * inner.E + outer.C * inner.F + outer.E,
            outer.B * inner.E + outer.D * inner.F + outer.F);
    }

    private readonly record struct BBox(double MinX, double MinY, double MaxX, double MaxY)
    {
        public static BBox FromPoints(List<(double X, double Y)> points) => new(
            points.Min(p => p.X), points.Min(p => p.Y),
            points.Max(p => p.X), points.Max(p => p.Y));
        public BBox Expand(double amount) =>
            new(MinX - amount, MinY - amount, MaxX + amount, MaxY + amount);
        public BBox Intersect(BBox other) => new(
            Math.Max(MinX, other.MinX), Math.Max(MinY, other.MinY),
            Math.Min(MaxX, other.MaxX), Math.Min(MaxY, other.MaxY));
    }

    private sealed record XObjectPlacement(double[]? BBox, Matrix? FormMatrix);

    private static Dictionary<string, XObjectPlacement> XObjectInfo(
        PdfDocumentReader doc, PdfPageNode page)
    {
        var result = new Dictionary<string, XObjectPlacement>();
        var resources = page.Dict.Get("Resources") ?? page.InheritedResources;
        if (resources is null || doc.Resolve(resources) is not PdfDict res) return result;
        if (res.Get("XObject") is not { } xoValue ||
            doc.Resolve(xoValue) is not PdfDict xobjects) return result;
        foreach (var (name, value) in xobjects.Entries)
        {
            if (doc.Resolve(value) is not PdfStream stream) continue;
            double[]? bbox = doc.ReadBox(stream.Dict.Get("BBox"));
            Matrix? formMatrix = null;
            if (doc.Resolve(stream.Dict.Get("Matrix") ?? new PdfNull()) is PdfArray m &&
                m.Items.Count >= 6)
            {
                double N(int i) => (doc.Resolve(m.Items[i]) as PdfNumber)?.Value ?? 0;
                formMatrix = new Matrix(N(0), N(1), N(2), N(3), N(4), N(5));
            }
            result[name] = new XObjectPlacement(bbox, formMatrix);
        }
        return result;
    }

    private static BBox PlacedBBox(Matrix ctm, XObjectPlacement? placement)
    {
        // Images occupy the unit square; forms occupy their /BBox under
        // CTM ∘ /Matrix.
        var matrix = placement?.FormMatrix is { } fm ? Matrix.Compose(ctm, fm) : ctm;
        double[] box = placement?.BBox ?? [0, 0, 1, 1];
        var corners = new[]
        {
            matrix.Apply(box[0], box[1]), matrix.Apply(box[2], box[1]),
            matrix.Apply(box[0], box[3]), matrix.Apply(box[2], box[3]),
        };
        return BBox.FromPoints(corners.ToList());
    }

    private static bool ContainsRef(PdfValue value) => value switch
    {
        PdfRef => true,
        PdfDict d => d.Entries.Values.Any(ContainsRef),
        PdfArray a => a.Items.Any(ContainsRef),
        _ => false,
    };

    private static string SerializeValue(PdfValue value) => value switch
    {
        PdfNull => "null",
        PdfBool b => b.Value ? "true" : "false",
        PdfNumber n => n.Raw,
        PdfName n => "/" + n.Value,
        PdfString s => "<" + Convert.ToHexString(s.Bytes) + ">",
        PdfArray a => "[" + string.Join(" ", a.Items.Select(SerializeValue)) + "]",
        PdfDict d => "<<" + string.Concat(d.Entries.Select(kv =>
            $" /{kv.Key} {SerializeValue(kv.Value)}")) + " >>",
        _ => "null",
    };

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
