// Typed Pdf* exceptions are the public error contract.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Ocr;

/// <summary>
/// Builds invisible-text-layer PDFs. Words are emitted with text render mode 3
/// (invisible) in a Type0/Identity-H font whose codes are the Unicode code
/// units themselves, with a ToUnicode CMap, positioned and horizontally
/// scaled over each recognized word box. No font program is embedded: the
/// text is never painted, only extracted/searched.
/// </summary>
internal static class SearchablePdfBuilder
{
    /// <summary>One-page PDF containing only the invisible text layer (for overlay).</summary>
    public static byte[] BuildTextLayerPdf(
        double pageWidthPoints, double pageHeightPoints,
        int imageWidth, int imageHeight, IReadOnlyList<PdfOcrWord> words)
    {
        var writer = new MiniPdfWriter();
        int contentRef = writer.AddStream(
            BuildContent(pageWidthPoints, pageHeightPoints, imageWidth, imageHeight, words));
        int fontRef = writer.Add(BuildFontObject(writer, words));
        int pagesRef = writer.Reserve();
        int pageRef = writer.Add(
            $"<< /Type /Page /Parent {pagesRef} 0 R " +
            $"/MediaBox [0 0 {Fmt(pageWidthPoints)} {Fmt(pageHeightPoints)}] " +
            $"/Resources << /Font << /F0 {fontRef} 0 R >> >> " +
            $"/Contents {contentRef} 0 R >>");
        writer.Set(pagesRef, $"<< /Type /Pages /Kids [{pageRef} 0 R] /Count 1 >>");
        int catalogRef = writer.Add($"<< /Type /Catalog /Pages {pagesRef} 0 R >>");
        return writer.Serialize(catalogRef);
    }

    /// <summary>Multi-page PDF: page image + invisible text layer per page.</summary>
    public static byte[] BuildImagePdf(
        IReadOnlyList<(byte[] Image, double Dpi, PdfOcrResult Result)> pages)
    {
        var writer = new MiniPdfWriter();
        int pagesRef = writer.Reserve();
        var pageRefs = new List<int>();
        foreach ((byte[] image, double dpi, PdfOcrResult result) in pages)
        {
            (int imageRef, int imgW, int imgH) = AddImage(writer, image);
            double pageWidth = imgW * 72.0 / dpi;
            double pageHeight = imgH * 72.0 / dpi;
            string imageContent =
                $"q {Fmt(pageWidth)} 0 0 {Fmt(pageHeight)} 0 0 cm /Im0 Do Q\n";
            byte[] textContent = BuildContent(pageWidth, pageHeight, imgW, imgH, result.Words);
            byte[] content = Encoding.ASCII.GetBytes(imageContent).Concat(textContent).ToArray();
            int contentRef = writer.AddStream(content);
            int fontRef = writer.Add(BuildFontObject(writer, result.Words));
            int pageRef = writer.Add(
                $"<< /Type /Page /Parent {pagesRef} 0 R " +
                $"/MediaBox [0 0 {Fmt(pageWidth)} {Fmt(pageHeight)}] " +
                $"/Resources << /Font << /F0 {fontRef} 0 R >> " +
                $"/XObject << /Im0 {imageRef} 0 R >> >> " +
                $"/Contents {contentRef} 0 R >>");
            pageRefs.Add(pageRef);
        }
        writer.Set(pagesRef,
            $"<< /Type /Pages /Kids [{string.Join(" ", pageRefs.Select(r => $"{r} 0 R"))}] " +
            $"/Count {pageRefs.Count} >>");
        int catalogRef = writer.Add($"<< /Type /Catalog /Pages {pagesRef} 0 R >>");
        return writer.Serialize(catalogRef);
    }

    private static (int Ref, int Width, int Height) AddImage(MiniPdfWriter writer, byte[] image)
    {
        if (image.Length >= 2 && image[0] == 0xFF && image[1] == 0xD8)
        {
            (int w, int h, int components) = JpegSize(image);
            string colorSpace = components switch
            {
                1 => "DeviceGray",
                4 => "DeviceCMYK",
                _ => "DeviceRGB",
            };
            string decode = components == 4 ? " /Decode [1 0 1 0 1 0 1 0]" : "";
            int reference = writer.AddStream(image,
                $"/Type /XObject /Subtype /Image /Width {w} /Height {h} " +
                $"/ColorSpace /{colorSpace} /BitsPerComponent 8 /Filter /DCTDecode{decode}",
                compress: false);
            return (reference, w, h);
        }
        (byte[] rgba, int width, int height) = PdfPngCodec.Decode(image);
        var rgb = new byte[width * height * 3];
        for (int i = 0, j = 0; i < rgba.Length; i += 4, j += 3)
        {
            int alpha = rgba[i + 3];
            rgb[j] = (byte)((rgba[i] * alpha + 255 * (255 - alpha)) / 255);
            rgb[j + 1] = (byte)((rgba[i + 1] * alpha + 255 * (255 - alpha)) / 255);
            rgb[j + 2] = (byte)((rgba[i + 2] * alpha + 255 * (255 - alpha)) / 255);
        }
        int imageRef = writer.AddStream(rgb,
            $"/Type /XObject /Subtype /Image /Width {width} /Height {height} " +
            "/ColorSpace /DeviceRGB /BitsPerComponent 8");
        return (imageRef, width, height);
    }

    private static (int Width, int Height, int Components) JpegSize(byte[] jpeg)
    {
        int pos = 2;
        while (pos + 9 < jpeg.Length)
        {
            if (jpeg[pos] != 0xFF) { pos++; continue; }
            byte marker = jpeg[pos + 1];
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                int height = (jpeg[pos + 5] << 8) | jpeg[pos + 6];
                int width = (jpeg[pos + 7] << 8) | jpeg[pos + 8];
                int components = jpeg[pos + 9];
                return (width, height, components);
            }
            int length = (jpeg[pos + 2] << 8) | jpeg[pos + 3];
            pos += 2 + length;
        }
        throw new PdfFormatException("ocr.image", "JPEG image has no frame header.");
    }

    private static byte[] BuildContent(double pageWidth, double pageHeight,
        int imageWidth, int imageHeight, IReadOnlyList<PdfOcrWord> words)
    {
        var sb = new StringBuilder();
        foreach (PdfOcrWord word in words)
        {
            if (string.IsNullOrWhiteSpace(word.Text)) continue;
            double x = word.Box.X * pageWidth / imageWidth;
            double widthPt = Math.Max(1, word.Box.Width * pageWidth / imageWidth);
            double heightPt = Math.Max(1, word.Box.Height * pageHeight / imageHeight);
            // DW is 625/1000 em per code. Size the font so the text advance
            // equals the word box width (capped by box height): extractors
            // that ignore Tz then still see correct inter-word gaps.
            double fontSize = Math.Max(1,
                Math.Min(heightPt, 1.6 * widthPt / Math.Max(1, word.Text.Length)));
            double baseline = pageHeight
                - (word.Box.Y + word.Box.Height * 0.85) * pageHeight / imageHeight;
            double hScale = 100;
            string hex = string.Concat(word.Text.Select(c => ((int)c).ToString("X4")));
            sb.Append("BT /F0 ").Append(Fmt(fontSize)).Append(" Tf 3 Tr ")
              .Append(Fmt(hScale)).Append(" Tz 1 0 0 1 ")
              .Append(Fmt(x)).Append(' ').Append(Fmt(baseline))
              .Append(" Tm <").Append(hex).Append("> Tj ET\n");
        }
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static string BuildFontObject(MiniPdfWriter writer, IReadOnlyList<PdfOcrWord> words)
    {
        var codepoints = new SortedSet<int>();
        foreach (PdfOcrWord word in words)
            foreach (char c in word.Text)
                codepoints.Add(c);
        var cmap = new StringBuilder();
        cmap.Append("/CIDInit /ProcSet findresource begin\n")
            .Append("12 dict begin\nbegincmap\n")
            .Append("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n")
            .Append("/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n")
            .Append("1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
        foreach (int[] chunk in codepoints.Chunk(100))
        {
            cmap.Append(chunk.Length).Append(" beginbfchar\n");
            foreach (int cp in chunk)
                cmap.Append('<').Append(cp.ToString("X4")).Append("> <")
                    .Append(cp.ToString("X4")).Append(">\n");
            cmap.Append("endbfchar\n");
        }
        cmap.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        int toUnicodeRef = writer.AddStream(Encoding.ASCII.GetBytes(cmap.ToString()));
        int descriptorRef = writer.Add(
            "<< /Type /FontDescriptor /FontName /MuonroiOcrInvisible /Flags 4 " +
            "/FontBBox [0 -200 1000 900] /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 >>");
        int descendantRef = writer.Add(
            "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /MuonroiOcrInvisible " +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
            $"/FontDescriptor {descriptorRef} 0 R /DW 625 >>");
        return "<< /Type /Font /Subtype /Type0 /BaseFont /MuonroiOcrInvisible " +
            "/Encoding /Identity-H " +
            $"/DescendantFonts [{descendantRef} 0 R] /ToUnicode {toUnicodeRef} 0 R >>";
    }

    internal static string Fmt(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>Minimal PDF serializer (xref table) for generated overlay/image PDFs.</summary>
internal sealed class MiniPdfWriter
{
    private readonly Dictionary<int, byte[]> _objects = new();
    private int _next = 1;

    public int Reserve() => _next++;

    public int Add(string body)
    {
        int id = _next++;
        _objects[id] = Encoding.ASCII.GetBytes(body);
        return id;
    }

    public void Set(int id, string body) => _objects[id] = Encoding.ASCII.GetBytes(body);

    public int AddStream(byte[] data, string extraDict = "", bool compress = true)
    {
        byte[] payload = data;
        string filter = "";
        if (compress)
        {
            using var memory = new MemoryStream();
            using (var zlib = new ZLibStream(memory, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(data);
            payload = memory.ToArray();
            filter = " /Filter /FlateDecode";
        }
        int id = _next++;
        using var body = new MemoryStream();
        body.Write(Encoding.ASCII.GetBytes(
            $"<< /Length {payload.Length}{filter} {extraDict} >>\nstream\n"));
        body.Write(payload);
        body.Write("\nendstream"u8);
        _objects[id] = body.ToArray();
        return id;
    }

    public byte[] Serialize(int catalogRef)
    {
        using var output = new MemoryStream();
        output.Write("%PDF-1.7\n%\xE2\xE3\xCF\xD3\n"u8);
        var offsets = new long[_next];
        for (int id = 1; id < _next; id++)
        {
            offsets[id] = output.Position;
            output.Write(Encoding.ASCII.GetBytes($"{id} 0 obj\n"));
            output.Write(_objects[id]);
            output.Write("\nendobj\n"u8);
        }
        long xref = output.Position;
        var sb = new StringBuilder();
        sb.Append("xref\n0 ").Append(_next).Append('\n');
        sb.Append("0000000000 65535 f \n");
        for (int id = 1; id < _next; id++)
            sb.Append(offsets[id].ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(_next)
          .Append(" /Root ").Append(catalogRef).Append(" 0 R >>\n")
          .Append("startxref\n").Append(xref).Append("\n%%EOF\n");
        output.Write(Encoding.ASCII.GetBytes(sb.ToString()));
        return output.ToArray();
    }
}
