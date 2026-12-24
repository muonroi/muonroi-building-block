using System.Xml.Linq;

namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// Unit tests for ISO 14289-1 (PDF/UA-1) structure tree construction, HTML-to-PDF structure role mapping,
/// marked-content operators, and PDF/UA-1 + PDF/A-2b XMP metadata emission.
/// </summary>
public sealed class PdfStructureTreeUnitTests
{
    [Theory]
    [InlineData("h1", "H1")]
    [InlineData("h2", "H2")]
    [InlineData("h3", "H3")]
    [InlineData("h4", "H4")]
    [InlineData("h5", "H5")]
    [InlineData("h6", "H6")]
    [InlineData("H1", "H1")]
    [InlineData("  h3  ", "H3")]
    [InlineData("p", "P")]
    [InlineData("div", "Div")]
    [InlineData("section", "Sect")]
    [InlineData("article", "Sect")]
    [InlineData("main", "Sect")]
    [InlineData("aside", "Sect")]
    [InlineData("header", "Div")]
    [InlineData("footer", "Div")]
    [InlineData("nav", "Div")]
    [InlineData("table", "Table")]
    [InlineData("thead", "THead")]
    [InlineData("tbody", "TBody")]
    [InlineData("tfoot", "TFoot")]
    [InlineData("tr", "TR")]
    [InlineData("th", "TH")]
    [InlineData("td", "TD")]
    [InlineData("ul", "L")]
    [InlineData("ol", "L")]
    [InlineData("li", "LI")]
    [InlineData("a", "Link")]
    [InlineData("img", "Figure")]
    [InlineData("svg", "Figure")]
    [InlineData("blockquote", "BlockQuote")]
    [InlineData("code", "Code")]
    [InlineData("pre", "Code")]
    [InlineData("span", "Span")]
    [InlineData("strong", "Span")]
    [InlineData("b", "Span")]
    [InlineData("em", "Span")]
    [InlineData("i", "Span")]
    [InlineData("u", "Span")]
    [InlineData("small", "Span")]
    [InlineData("label", "Span")]
    [InlineData(null, "P")]
    [InlineData("", "P")]
    [InlineData("   ", "P")]
    [InlineData("custom-widget", "P")]
    public void MapHtmlTagToStructureType_MapsStandardAndFallbackTags(string? htmlTag, string expected)
    {
        string actual = PdfStructureTreeBuilder.MapHtmlTagToStructureType(htmlTag);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void MarkedContentOperators_EmitValidPdfSyntax()
    {
        Assert.Equal("/H1 << /MCID 0 >> BDC\n", PdfStructureTreeBuilder.BeginMarkedContent("H1", 0));
        Assert.Equal("/Figure << /MCID 7 >> BDC\n", PdfStructureTreeBuilder.BeginMarkedContent("/Figure", 7));
        Assert.Equal("EMC\n", PdfStructureTreeBuilder.EndMarkedContent());
        Assert.Equal("/Artifact BMC\n", PdfStructureTreeBuilder.BeginArtifact());
    }

    [Fact]
    public void EmitStructureTree_MultiPageWithAltAndEmptyPage_EmitsValidRootDocumentParentTreeAndElements()
    {
        var builder = new PdfStructureTreeBuilder();
        Assert.False(builder.HasEntries);

        // Page 0: H1 (mcid 0), Figure with Alt (mcid 1)
        int mcid00 = builder.RegisterMarkedContent(0, "H1");
        int mcid01 = builder.RegisterMarkedContent(0, "Figure", altText: "Company Logo");

        // Page 1: P (mcid 0), TD with ActualText (mcid 1)
        int mcid10 = builder.RegisterMarkedContent(1, "P");
        int mcid11 = builder.RegisterMarkedContent(1, "TD", actualText: "1,250.00 VND");

        // Page 2: intentionally empty (verifies empty page /Nums [ ... 2 [] ] entry)
        Assert.True(builder.HasEntries);
        Assert.Equal(4, builder.EntryCount);
        Assert.Equal(0, mcid00);
        Assert.Equal(1, mcid01);
        Assert.Equal(0, mcid10);
        Assert.Equal(1, mcid11);
        Assert.Equal(0, builder.GetStructParentsKey(0));
        Assert.Equal(1, builder.GetStructParentsKey(1));
        Assert.Equal(2, builder.GetStructParentsKey(2));

        int nextId = 100;
        var emitted = new Dictionary<int, string>();
        int[] pageObjIds = [10, 20, 30];

        int rootId = builder.EmitStructureTree(
            reserveId: () => nextId++,
            writeDictObject: (id, dict) => emitted[id] = dict,
            pageObjIds: pageObjIds,
            formatPdfString: (text, _) => $"({text})");

        // Reserved IDs: 100 = StructTreeRoot, 101 = Document, 102 = ParentTree, 103..106 = StructElem
        Assert.Equal(100, rootId);
        Assert.Equal(7, emitted.Count);

        // /StructTreeRoot
        Assert.Equal(
            "<< /Type /StructTreeRoot /K 101 0 R /ParentTree 102 0 R /ParentTreeNextKey 3 /RoleMap << /THead /THead /TBody /TBody /TFoot /TFoot >> >>",
            emitted[100]);

        // /Document root StructElem
        Assert.Equal(
            "<< /Type /StructElem /S /Document /P 100 0 R /K [ 103 0 R 104 0 R 105 0 R 106 0 R ] >>",
            emitted[101]);

        // /ParentTree number tree covering all 3 pages including empty page 2
        Assert.Equal(
            "<< /Nums [ 0 [ 103 0 R 104 0 R ] 1 [ 105 0 R 106 0 R ] 2 [] ] >>",
            emitted[102]);

        // Individual StructElems
        Assert.Equal("<< /Type /StructElem /S /H1 /P 101 0 R /Pg 10 0 R /K 0 >>", emitted[103]);
        Assert.Equal("<< /Type /StructElem /S /Figure /P 101 0 R /Pg 10 0 R /K 1 /Alt (Company Logo) >>", emitted[104]);
        Assert.Equal("<< /Type /StructElem /S /P /P 101 0 R /Pg 20 0 R /K 0 >>", emitted[105]);
        Assert.Equal("<< /Type /StructElem /S /TD /P 101 0 R /Pg 20 0 R /K 1 /ActualText (1,250.00 VND) >>", emitted[106]);
    }

    [Fact]
    public void EmitStructureTree_WithParentElementIndex_NestsChildUnderParentAndKeepsParentTreeFlatPerPage()
    {
        var builder = new PdfStructureTreeBuilder();

        int tableIndex = builder.EntryCount;
        int tableMcid = builder.RegisterMarkedContent(0, "Table");
        int rowMcid = builder.RegisterMarkedContent(0, "TR", parentElementIndex: tableIndex);

        Assert.Equal(0, tableMcid);
        Assert.Equal(1, rowMcid);

        int nextId = 50;
        var emitted = new Dictionary<int, string>();

        int rootId = builder.EmitStructureTree(
            reserveId: () => nextId++,
            writeDictObject: (id, dict) => emitted[id] = dict,
            pageObjIds: [5],
            formatPdfString: (text, _) => $"({text})");

        Assert.Equal(50, rootId);
        // 51 = Document (only lists top-level Table 53 0 R), 52 = ParentTree, 53 = Table, 54 = TR
        Assert.Equal("<< /Type /StructElem /S /Document /P 50 0 R /K [ 53 0 R ] >>", emitted[51]);
        Assert.Equal("<< /Nums [ 0 [ 53 0 R 54 0 R ] ] >>", emitted[52]);
        Assert.Equal("<< /Type /StructElem /S /Table /P 51 0 R /Pg 5 0 R /K [ 0 54 0 R ] >>", emitted[53]);
        Assert.Equal("<< /Type /StructElem /S /TR /P 53 0 R /Pg 5 0 R /K 1 >>", emitted[54]);
    }

    [Fact]
    public void RegisterMarkedContent_InvalidPageIndex_ThrowsPdfFormatException()
    {
        var builder = new PdfStructureTreeBuilder();
        PdfFormatException ex = Assert.Throws<PdfFormatException>(() => builder.RegisterMarkedContent(-1, "P"));
        Assert.Equal("PDFUA-INVALID-PAGE", ex.RuleId);
    }

    [Fact]
    public void EmitStructureTree_PageIndexExceedsPageObjIds_ThrowsPdfFormatException()
    {
        var builder = new PdfStructureTreeBuilder();
        builder.RegisterMarkedContent(2, "P");

        int nextId = 1;
        PdfFormatException ex = Assert.Throws<PdfFormatException>(() =>
            builder.EmitStructureTree(
                reserveId: () => nextId++,
                writeDictObject: (_, _) => { },
                pageObjIds: [10, 20],
                formatPdfString: (text, _) => $"({text})"));

        Assert.Equal("PDFUA-PAGE-OUT-OF-RANGE", ex.RuleId);
    }

    [Fact]
    public void BuildXmpMetadata_StandalonePdfUa1_EmitsPdfUaPart1AndDefaultTitleFallback()
    {
        byte[] xmpBytes = PdfAConformanceHelper.BuildXmpMetadata(
            metadata: null,
            isoTimestamp: "2026-01-01T00:00:00Z",
            includePdfA2b: false,
            includePdfUa1: true);

        string xml = Encoding.UTF8.GetString(xmpBytes);

        Assert.Contains("xmlns:pdfuaid=\"http://www.aiim.org/pdfua/ns/id/\"", xml, StringComparison.Ordinal);
        Assert.Contains("<pdfuaid:part>1</pdfuaid:part>", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("xmlns:pdfaid=", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("<pdfaid:part>", xml, StringComparison.Ordinal);
        Assert.Contains("<dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">Document</rdf:li></rdf:Alt></dc:title>", xml, StringComparison.Ordinal);

        // Verify well-formed XML packet payload
        string innerXml = ExtractXmpMetaElement(xml);
        XDocument parsed = XDocument.Parse(innerXml);
        Assert.NotNull(parsed.Root);
    }

    [Fact]
    public void BuildXmpMetadata_CombinedPdfA2bAndPdfUa1_EmitsBothNamespacesAndPreservesExplicitTitle()
    {
        var metadata = new PdfDocumentMetadata
        {
            Title = "Accessible Archival Invoice",
            Author = "Muonroi Corp",
            Language = "en-US"
        };

        byte[] xmpBytes = PdfAConformanceHelper.BuildXmpMetadata(
            metadata: metadata,
            isoTimestamp: "2026-01-01T00:00:00Z",
            includePdfA2b: true,
            includePdfUa1: true);

        string xml = Encoding.UTF8.GetString(xmpBytes);

        Assert.Contains("xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\"", xml, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:part>2</pdfaid:part>", xml, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:conformance>B</pdfaid:conformance>", xml, StringComparison.Ordinal);
        Assert.Contains("xmlns:pdfuaid=\"http://www.aiim.org/pdfua/ns/id/\"", xml, StringComparison.Ordinal);
        Assert.Contains("<pdfuaid:part>1</pdfuaid:part>", xml, StringComparison.Ordinal);
        Assert.Contains("<dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">Accessible Archival Invoice</rdf:li></rdf:Alt></dc:title>", xml, StringComparison.Ordinal);

        string innerXml = ExtractXmpMetaElement(xml);
        XDocument parsed = XDocument.Parse(innerXml);
        Assert.NotNull(parsed.Root);
    }

    [Fact]
    public void BuildXmpMetadata_DefaultArguments_BackwardCompatiblePdfA2bOnly()
    {
        byte[] xmpBytes = PdfAConformanceHelper.BuildXmpMetadata(
            metadata: null,
            isoTimestamp: "2000-01-01T00:00:00Z");

        string xml = Encoding.UTF8.GetString(xmpBytes);

        Assert.Contains("xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\"", xml, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:part>2</pdfaid:part>", xml, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:conformance>B</pdfaid:conformance>", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("pdfuaid", xml, StringComparison.Ordinal);
        Assert.Contains("<dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\"></rdf:li></rdf:Alt></dc:title>", xml, StringComparison.Ordinal);
    }

    private static string ExtractXmpMetaElement(string xmpPacket)
    {
        int start = xmpPacket.IndexOf("<x:xmpmeta", StringComparison.Ordinal);
        int end = xmpPacket.IndexOf("</x:xmpmeta>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "Expected <x:xmpmeta>...</x:xmpmeta> envelope.");
        return xmpPacket[start..(end + "</x:xmpmeta>".Length)];
    }
}
