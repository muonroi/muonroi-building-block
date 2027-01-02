using Muonroi.Pdf.Manipulation;

namespace Muonroi.Pdf.Tests.Manipulation;

/// <summary>
/// Regression tests for ExtractTextAsync returning empty/garbled text on
/// OCR searchable layers (render mode 3, ToUnicode, form XObject) as
/// produced by external OCR tools, while pdftotext extracts them fine.
/// Each variant below failed before the fix.
/// </summary>
public sealed class OcrTextLayerExtractionTests
{
    private const string Text = "HÓA ĐƠN";
    private const string HexText = "<004800D300410020011001A0004E>";
    private const string FormText =
        "BT /F0 24 Tf 3 Tr 100 Tz 1 0 0 1 100 700 Tm " + HexText + " Tj ET";

    private static string CMap(string codespace = "<0000> <FFFF>")
    {
        var entries = string.Join("\n",
            Text.Select(c => $"<{(int)c:X4}> <{(int)c:X4}>"));
        return "/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n" +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n" +
            "/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n" +
            $"1 begincodespacerange\n{codespace}\nendcodespacerange\n" +
            $"{Text.Length} beginbfchar\n{entries}\nendbfchar\n" +
            "endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n";
    }

    private static byte[] B(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] Stream(string content, string dict = "") =>
        Stream(Encoding.ASCII.GetBytes(content), dict);

    private static byte[] Stream(byte[] data, string dict = "")
    {
        using var ms = new MemoryStream();
        ms.Write(B($"<< /Length {data.Length} {dict} >>\nstream\n"));
        ms.Write(data);
        ms.Write("\nendstream"u8);
        return ms.ToArray();
    }

    private static byte[] MiniPdf(List<byte[]> objects, int catalogRef)
    {
        using var output = new MemoryStream();
        output.Write("%PDF-1.7\n"u8);
        var offsets = new long[objects.Count + 1];
        for (int i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = output.Position;
            output.Write(B($"{i + 1} 0 obj\n"));
            output.Write(objects[i]);
            output.Write("\nendobj\n"u8);
        }
        long xref = output.Position;
        var sb = new StringBuilder($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        for (int i = 1; i <= objects.Count; i++)
            sb.Append(offsets[i].ToString("D10")).Append(" 00000 n \n");
        sb.Append($"trailer\n<< /Size {objects.Count + 1} /Root {catalogRef} 0 R >>\n" +
                  $"startxref\n{xref}\n%%EOF\n");
        output.Write(B(sb.ToString()));
        return output.ToArray();
    }

    /// <summary>
    /// Objects: 1 page content, 2 form, 3 page, 4 pages, 5 catalog,
    /// 6 font, 7 descendant, 8 descriptor, 9 ToUnicode.
    /// </summary>
    private static byte[] OcrLayerPdf(
        string pageContent = "q /Fm0 Do Q",
        string formDict = "/Type /XObject /Subtype /Form /BBox [0 0 595 842] " +
                          "/Resources << /Font << /F0 6 0 R >> >>",
        string formContent = FormText,
        string pageResources = "<< /XObject << /Fm0 2 0 R >> >>",
        string? fontObject = null,
        string? cmap = null) =>
        MiniPdf(
        [
            Stream(pageContent),
            Stream(formContent, formDict),
            B("<< /Type /Page /Parent 4 0 R /MediaBox [0 0 595 842] " +
              $"/Resources {pageResources} /Contents 1 0 R >>"),
            B("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            B("<< /Type /Catalog /Pages 4 0 R >>"),
            B(fontObject ??
              "<< /Type /Font /Subtype /Type0 /BaseFont /GlyphLess " +
              "/Encoding /Identity-H /DescendantFonts [7 0 R] /ToUnicode 9 0 R >>"),
            B("<< /Type /Font /Subtype /CIDFontType2 /BaseFont /GlyphLess " +
              "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
              "/FontDescriptor 8 0 R /DW 625 >>"),
            B("<< /Type /FontDescriptor /FontName /GlyphLess /Flags 4 " +
              "/FontBBox [0 -200 1000 900] /Ascent 800 /Descent -200 " +
              "/CapHeight 700 /StemV 80 >>"),
            Stream(cmap ?? CMap()),
        ], catalogRef: 5);

    [Fact]
    public async Task ExtractText_OcrFormLayer_Vietnamese()
    {
        var texts = await PdfManipulator.ExtractTextAsync(OcrLayerPdf());
        texts[0].Should().Contain(Text);
    }

    [Fact]
    public async Task ExtractText_OcrFormWithoutSubtype_Vietnamese()
    {
        // Some OCR grafts omit /Subtype on the form XObject.
        byte[] pdf = OcrLayerPdf(
            formDict: "/Type /XObject /BBox [0 0 595 842] " +
                      "/Resources << /Font << /F0 6 0 R >> >>");
        var texts = await PdfManipulator.ExtractTextAsync(pdf);
        texts[0].Should().Contain(Text);
    }

    [Fact]
    public async Task ExtractText_OcrFormFontDefinedAtPageLevel_Vietnamese()
    {
        // Form carries partial /Resources; the font lives at page level.
        // Previously this decoded as NUL-separated garbage.
        byte[] pdf = OcrLayerPdf(
            formDict: "/Type /XObject /Subtype /Form /BBox [0 0 595 842] " +
                      "/Resources << /ExtGState << >> >>",
            pageResources: "<< /XObject << /Fm0 2 0 R >> /Font << /F0 6 0 R >> >>");
        var texts = await PdfManipulator.ExtractTextAsync(pdf);
        texts[0].Should().Contain(Text);
    }

    [Fact]
    public async Task ExtractText_CidFontType2Direct_CodespaceWithoutSpace_Vietnamese()
    {
        byte[] pdf = OcrLayerPdf(
            fontObject: "<< /Type /Font /Subtype /CIDFontType2 /BaseFont /GlyphLess " +
                        "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) " +
                        "/Supplement 0 >> /FontDescriptor 8 0 R /DW 625 " +
                        "/ToUnicode 9 0 R >>",
            cmap: CMap("<0000><FFFF>"));
        var texts = await PdfManipulator.ExtractTextAsync(pdf);
        texts[0].Should().Contain(Text);
    }

    [Fact]
    public async Task ExtractText_InlineImageEiOnOwnLine_BeforeOcrForm_Vietnamese()
    {
        // Scanned pages with inline images: EI preceded by newline (and
        // EI-like bytes inside the image data) must not swallow the rest
        // of the content stream, including the OCR form Do.
        byte[] imageData = [255, 0, 0, 0, 255, 0, (byte)' ', (byte)'E', (byte)'I', 0, 0, 255];
        using var content = new MemoryStream();
        content.Write(B("q 595 0 0 842 0 0 cm BI /W 2 /H 2 /CS /RGB /BPC 8 ID "));
        content.Write(imageData);
        content.Write(B("\nEI Q\nq /Fm0 Do Q"));
        byte[] pdf = MiniPdf(
        [
            Stream(content.ToArray()),
            Stream(FormText,
                "/Type /XObject /Subtype /Form /BBox [0 0 595 842] " +
                "/Resources << /Font << /F0 6 0 R >> >>"),
            B("<< /Type /Page /Parent 4 0 R /MediaBox [0 0 595 842] " +
              "/Resources << /XObject << /Fm0 2 0 R >> >> /Contents 1 0 R >>"),
            B("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            B("<< /Type /Catalog /Pages 4 0 R >>"),
            B("<< /Type /Font /Subtype /Type0 /BaseFont /GlyphLess " +
              "/Encoding /Identity-H /DescendantFonts [7 0 R] /ToUnicode 9 0 R >>"),
            B("<< /Type /Font /Subtype /CIDFontType2 /BaseFont /GlyphLess " +
              "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
              "/FontDescriptor 8 0 R /DW 625 >>"),
            B("<< /Type /FontDescriptor /FontName /GlyphLess /Flags 4 " +
              "/FontBBox [0 -200 1000 900] /Ascent 800 /Descent -200 " +
              "/CapHeight 700 /StemV 80 >>"),
            Stream(CMap()),
        ], catalogRef: 5);
        var texts = await PdfManipulator.ExtractTextAsync(pdf);
        texts[0].Should().Contain(Text);
    }
}
