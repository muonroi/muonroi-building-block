using System.Globalization;
using System.Xml.Linq;

namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// Structural verification for ISO 19005-3 (PDF/A-3b/-3u), embedded associated files
/// (<c>/AF</c> + <c>/Names /EmbeddedFiles</c>) and Factur-X 1.0 / ZUGFeRD 2.x hybrid
/// e-invoice packaging. No veraPDF/Java is available on the build host, so these are
/// structural assertions (XMP identification, Filespec/EF round-trip, name tree),
/// not a full ISO 19005-3 validation.
/// </summary>
public sealed class PdfA3FacturXTests
{
    private const string InvoiceHtml =
        "<html><body><h1>Invoice INV-2026-001</h1><p>Total due: 121.00 EUR</p></body></html>";

    private static readonly byte[] InvoiceXml = Encoding.UTF8.GetBytes(
        """
        <?xml version="1.0" encoding="UTF-8"?>
        <rsm:CrossIndustryInvoice xmlns:rsm="urn:un:unece:uncefact:data:standard:CrossIndustryInvoice:100"
            xmlns:ram="urn:un:unece:uncefact:data:standard:ReusableAggregateBusinessInformationEntity:100">
          <rsm:ExchangedDocumentContext>
            <ram:GuidelineSpecifiedDocumentContextParameter>
              <ram:ID>urn:cen.eu:en16931:2017</ram:ID>
            </ram:GuidelineSpecifiedDocumentContextParameter>
          </rsm:ExchangedDocumentContext>
          <rsm:ExchangedDocument><ram:ID>INV-2026-001</ram:ID></rsm:ExchangedDocument>
        </rsm:CrossIndustryInvoice>
        """);

    private static async Task<byte[]> RenderAsync(PdfRenderOptions options)
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(InvoiceHtml, options);
        return pdf;
    }

    [Fact]
    public async Task PdfA3b_WithAttachment_EmitsAfFilespecEmbeddedFileAndNameTree()
    {
        byte[] csv = Encoding.UTF8.GetBytes("item,qty,price\nWidget,2,50.00\n");
        byte[] pdf = await RenderAsync(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA3b,
            Metadata = new PdfDocumentMetadata { Title = "Invoice INV-2026-001", Language = "en-US" },
            Attachments =
            [
                new PdfAttachment
                {
                    FileName = "lines.csv",
                    MimeType = "text/csv",
                    Description = "Invoice lines",
                    Relationship = PdfAttachmentRelationship.Supplement,
                    Data = csv
                }
            ]
        });

        string latin1 = Encoding.Latin1.GetString(pdf);
        string utf8 = Encoding.UTF8.GetString(pdf);

        // PDF/A-3b identification + OutputIntent, same shape as the A-2b path.
        Assert.Contains("<pdfaid:part>3</pdfaid:part>", utf8, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:conformance>B</pdfaid:conformance>", utf8, StringComparison.Ordinal);
        Assert.Contains("/OutputIntents [", latin1, StringComparison.Ordinal);
        Assert.Contains("/Metadata ", latin1, StringComparison.Ordinal);

        // Catalog /AF + /Names /EmbeddedFiles, Filespec and EmbeddedFile stream.
        Assert.Contains("/AF [", latin1, StringComparison.Ordinal);
        Assert.Contains("/Names << /EmbeddedFiles ", latin1, StringComparison.Ordinal);
        Assert.Contains("/Type /Filespec", latin1, StringComparison.Ordinal);
        Assert.Contains("/F (lines.csv) /UF (lines.csv)", latin1, StringComparison.Ordinal);
        Assert.Contains("/Desc (Invoice lines)", latin1, StringComparison.Ordinal);
        Assert.Contains("/AFRelationship /Supplement", latin1, StringComparison.Ordinal);
        Assert.Contains("/Type /EmbeddedFile /Subtype /text#2Fcsv", latin1, StringComparison.Ordinal);
        Assert.Contains($"/Params << /Size {csv.Length} ", latin1, StringComparison.Ordinal);
        Assert.Contains("/CheckSum <", latin1, StringComparison.Ordinal);

        // Name tree maps the file name to the Filespec object.
        Match nameTree = Regex.Match(latin1, @"/Names \[ \(lines\.csv\) (\d+) 0 R \]");
        Assert.True(nameTree.Success, "EmbeddedFiles name tree must map (lines.csv) to a Filespec.");
        Assert.Contains($"/AF [ {nameTree.Groups[1].Value} 0 R ]", latin1, StringComparison.Ordinal);

        // Embedded bytes round-trip byte-for-byte after FlateDecode.
        Assert.Equal(csv, ExtractEmbeddedFileBytes(pdf));
    }

    [Fact]
    public async Task PdfA3u_DeclaresPart3ConformanceU()
    {
        byte[] pdf = await RenderAsync(new PdfRenderOptions { Conformance = PdfAConformance.PdfA3u });
        string utf8 = Encoding.UTF8.GetString(pdf);
        Assert.Contains("<pdfaid:part>3</pdfaid:part>", utf8, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:conformance>U</pdfaid:conformance>", utf8, StringComparison.Ordinal);
        Assert.Contains("/ToUnicode ", Encoding.Latin1.GetString(pdf), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FacturX_WithoutConformance_AutoUpgradesToPdfA3bAndEmbedsXml()
    {
        byte[] pdf = await RenderAsync(new PdfRenderOptions
        {
            Metadata = new PdfDocumentMetadata { Title = "Invoice INV-2026-001" },
            FacturX = new PdfFacturXOptions { Xml = InvoiceXml, Profile = PdfFacturXProfile.En16931 }
        });

        string latin1 = Encoding.Latin1.GetString(pdf);
        string utf8 = Encoding.UTF8.GetString(pdf);

        Assert.Contains("<pdfaid:part>3</pdfaid:part>", utf8, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:conformance>B</pdfaid:conformance>", utf8, StringComparison.Ordinal);
        Assert.Contains("/OutputIntents [", latin1, StringComparison.Ordinal);

        // fx: identification properties (Factur-X 1.0).
        Assert.Contains("xmlns:fx=\"urn:factur-x:pdfa:CrossIndustryDocument:invoice:1p0#\"", utf8, StringComparison.Ordinal);
        Assert.Contains("<fx:DocumentType>INVOICE</fx:DocumentType>", utf8, StringComparison.Ordinal);
        Assert.Contains("<fx:DocumentFileName>factur-x.xml</fx:DocumentFileName>", utf8, StringComparison.Ordinal);
        Assert.Contains("<fx:Version>1.0</fx:Version>", utf8, StringComparison.Ordinal);
        Assert.Contains("<fx:ConformanceLevel>EN 16931</fx:ConformanceLevel>", utf8, StringComparison.Ordinal);

        // pdfaExtension:schemas declaration for the custom fx schema.
        Assert.Contains("<pdfaExtension:schemas>", utf8, StringComparison.Ordinal);
        Assert.Contains(
            "<pdfaSchema:namespaceURI>urn:factur-x:pdfa:CrossIndustryDocument:invoice:1p0#</pdfaSchema:namespaceURI>",
            utf8, StringComparison.Ordinal);
        Assert.Contains("<pdfaSchema:prefix>fx</pdfaSchema:prefix>", utf8, StringComparison.Ordinal);
        foreach (string property in new[] { "DocumentType", "DocumentFileName", "Version", "ConformanceLevel" })
            Assert.Contains($"<pdfaProperty:name>{property}</pdfaProperty:name>", utf8, StringComparison.Ordinal);

        // The whole XMP packet is well-formed XML.
        int xmpStart = utf8.IndexOf("<x:xmpmeta", StringComparison.Ordinal);
        int xmpEnd = utf8.IndexOf("</x:xmpmeta>", StringComparison.Ordinal) + "</x:xmpmeta>".Length;
        Assert.True(xmpStart >= 0 && xmpEnd > xmpStart, "XMP packet not found.");
        XDocument.Parse(utf8[xmpStart..xmpEnd]);

        // factur-x.xml attachment: Alternative relationship, text/xml, exact bytes.
        Assert.Contains("/F (factur-x.xml) /UF (factur-x.xml)", latin1, StringComparison.Ordinal);
        Assert.Contains("/AFRelationship /Alternative", latin1, StringComparison.Ordinal);
        Assert.Contains("/Type /EmbeddedFile /Subtype /text#2Fxml", latin1, StringComparison.Ordinal);
        Assert.Contains("/Names [ (factur-x.xml) ", latin1, StringComparison.Ordinal);
        Assert.Equal(InvoiceXml, ExtractEmbeddedFileBytes(pdf));
    }

    [Theory]
    [InlineData(PdfFacturXProfile.Minimum, "MINIMUM")]
    [InlineData(PdfFacturXProfile.BasicWl, "BASIC WL")]
    [InlineData(PdfFacturXProfile.Basic, "BASIC")]
    [InlineData(PdfFacturXProfile.En16931, "EN 16931")]
    [InlineData(PdfFacturXProfile.Extended, "EXTENDED")]
    public async Task FacturX_Profile_UsesExactConformanceLevelSpelling(PdfFacturXProfile profile, string expected)
    {
        byte[] pdf = await RenderAsync(new PdfRenderOptions
        {
            FacturX = new PdfFacturXOptions { Xml = InvoiceXml, Profile = profile }
        });
        Assert.Contains(
            $"<fx:ConformanceLevel>{expected}</fx:ConformanceLevel>",
            Encoding.UTF8.GetString(pdf), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FacturX_WithPdfA3u_KeepsConformanceU()
    {
        byte[] pdf = await RenderAsync(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA3u,
            FacturX = new PdfFacturXOptions { Xml = InvoiceXml }
        });
        string utf8 = Encoding.UTF8.GetString(pdf);
        Assert.Contains("<pdfaid:part>3</pdfaid:part>", utf8, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:conformance>U</pdfaid:conformance>", utf8, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FacturX_WithPdfA2b_ThrowsConflict()
    {
        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(() => RenderAsync(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA2b,
            FacturX = new PdfFacturXOptions { Xml = InvoiceXml }
        }));
        Assert.Equal("FACTURX-PDFA-CONFLICT", ex.RuleId);
    }

    [Theory]
    [InlineData(PdfAConformance.PdfA2b)]
    [InlineData(PdfAConformance.PdfA3b)]
    [InlineData(PdfAConformance.PdfA3u)]
    public async Task PdfA_WithEncryption_ThrowsConflict(PdfAConformance conformance)
    {
        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(() => RenderAsync(new PdfRenderOptions
        {
            Conformance = conformance,
            Encryption = new PdfEncryptionOptions { UserPassword = "secret" }
        }));
        Assert.Equal("PDFA-ENCRYPT-CONFLICT", ex.RuleId);
    }

    [Fact]
    public async Task FacturX_WithEncryption_ThrowsConflict()
    {
        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(() => RenderAsync(new PdfRenderOptions
        {
            FacturX = new PdfFacturXOptions { Xml = InvoiceXml },
            Encryption = new PdfEncryptionOptions { UserPassword = "secret" }
        }));
        Assert.Equal("PDFA-ENCRYPT-CONFLICT", ex.RuleId);
    }

    [Fact]
    public async Task Attachment_WithPdfA2b_ThrowsConflict()
    {
        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(() => RenderAsync(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA2b,
            Attachments = [new PdfAttachment { FileName = "a.txt", Data = "x"u8.ToArray() }]
        }));
        Assert.Equal("PDFA-ATTACHMENT-CONFLICT", ex.RuleId);
    }

    [Theory]
    [InlineData("<invoice><unclosed>")]
    [InlineData("not xml at all")]
    [InlineData("<!DOCTYPE x [<!ENTITY e \"boom\">]><x>&e;</x>")]
    public async Task FacturX_MalformedXml_Throws(string xml)
    {
        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(() => RenderAsync(new PdfRenderOptions
        {
            FacturX = new PdfFacturXOptions { Xml = Encoding.UTF8.GetBytes(xml) }
        }));
        Assert.Equal("FACTURX-XML-INVALID", ex.RuleId);
    }

    [Fact]
    public async Task FacturX_EmptyXml_Throws()
    {
        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(() => RenderAsync(new PdfRenderOptions
        {
            FacturX = new PdfFacturXOptions { Xml = [] }
        }));
        Assert.Equal("FACTURX-XML-MISSING", ex.RuleId);
    }

    [Fact]
    public async Task Attachment_FileNameIsSanitizedToFinalComponent()
    {
        byte[] pdf = await RenderAsync(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA3b,
            Attachments =
            [
                new PdfAttachment { FileName = "../../etc/notes.txt", Data = "hi"u8.ToArray() },
                new PdfAttachment { FileName = @"C:\temp\data.bin", Data = [1, 2, 3] }
            ]
        });
        string latin1 = Encoding.Latin1.GetString(pdf);
        Assert.Contains("/F (notes.txt)", latin1, StringComparison.Ordinal);
        Assert.Contains("/F (data.bin)", latin1, StringComparison.Ordinal);
        Assert.DoesNotContain("../", latin1, StringComparison.Ordinal);
        // Name tree keys are sorted ordinally (check within the /Names [...] array).
        Match nameTree = Regex.Match(latin1, @"/Names \[ \(data\.bin\) \d+ 0 R \(notes\.txt\) \d+ 0 R \]");
        Assert.True(nameTree.Success, "EmbeddedFiles name tree must list keys in sorted order.");
    }

    [Fact]
    public async Task Attachment_DuplicateOrInvalidInputs_ThrowTypedErrors()
    {
        PdfFormatException duplicate = await Assert.ThrowsAsync<PdfFormatException>(() => RenderAsync(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA3b,
            Attachments =
            [
                new PdfAttachment { FileName = "a.txt", Data = [1] },
                new PdfAttachment { FileName = "A.TXT", Data = [2] }
            ]
        }));
        Assert.Equal("ATTACHMENT-DUPLICATE-NAME", duplicate.RuleId);

        PdfFormatException badMime = await Assert.ThrowsAsync<PdfFormatException>(() => RenderAsync(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA3b,
            Attachments = [new PdfAttachment { FileName = "a.txt", MimeType = "not a mime", Data = [1] }]
        }));
        Assert.Equal("ATTACHMENT-MIMETYPE-INVALID", badMime.RuleId);

        PdfFormatException badName = await Assert.ThrowsAsync<PdfFormatException>(() => RenderAsync(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA3b,
            Attachments = [new PdfAttachment { FileName = "../", Data = [1] }]
        }));
        Assert.Equal("ATTACHMENT-FILENAME-INVALID", badName.RuleId);
    }

    [Fact]
    public async Task Attachment_SizeAndCountCaps_ThrowInputLimit()
    {
        PdfInputLimitException tooLarge = await Assert.ThrowsAsync<PdfInputLimitException>(() => RenderAsync(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA3b,
            Attachments = [new PdfAttachment { FileName = "big.bin", Data = new byte[32 * 1024 * 1024 + 1] }]
        }));
        Assert.Equal("ATTACHMENT-SIZE-LIMIT", tooLarge.RuleId);

        PdfInputLimitException tooMany = await Assert.ThrowsAsync<PdfInputLimitException>(() => RenderAsync(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA3b,
            Attachments = Enumerable.Range(0, 33)
                .Select(i => new PdfAttachment { FileName = $"f{i}.txt", Data = [1] })
                .ToArray()
        }));
        Assert.Equal("ATTACHMENT-COUNT-LIMIT", tooMany.RuleId);
    }

    [Fact]
    public async Task PdfA2b_Regression_UnchangedAndNoEmbeddedFiles()
    {
        byte[] pdf = await RenderAsync(new PdfRenderOptions { Conformance = PdfAConformance.PdfA2b });
        string latin1 = Encoding.Latin1.GetString(pdf);
        string utf8 = Encoding.UTF8.GetString(pdf);
        Assert.Contains("<pdfaid:part>2</pdfaid:part>", utf8, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:conformance>B</pdfaid:conformance>", utf8, StringComparison.Ordinal);
        Assert.Contains("/OutputIntents [", latin1, StringComparison.Ordinal);
        Assert.DoesNotContain("/EmbeddedFiles", latin1, StringComparison.Ordinal);
        Assert.DoesNotContain("/Type /Filespec", latin1, StringComparison.Ordinal);
        Assert.DoesNotContain("fx:DocumentType", utf8, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlainRender_HasNoEmbeddedFilesOrPdfAIdentification()
    {
        byte[] pdf = await RenderAsync(new PdfRenderOptions());
        string latin1 = Encoding.Latin1.GetString(pdf);
        Assert.DoesNotContain("/EmbeddedFiles", latin1, StringComparison.Ordinal);
        Assert.DoesNotContain("/AF [", latin1, StringComparison.Ordinal);
        Assert.DoesNotContain("pdfaid:part", latin1, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Attachment_WithoutConformance_EmbedsWithoutPdfAClaim()
    {
        byte[] pdf = await RenderAsync(new PdfRenderOptions
        {
            Attachments = [new PdfAttachment { FileName = "readme.txt", MimeType = "text/plain", Data = "hello"u8.ToArray() }]
        });
        string latin1 = Encoding.Latin1.GetString(pdf);
        Assert.Contains("/Type /Filespec", latin1, StringComparison.Ordinal);
        Assert.DoesNotContain("pdfaid:part", latin1, StringComparison.Ordinal);
        Assert.Equal("hello"u8.ToArray(), ExtractEmbeddedFileBytes(pdf));
    }

    [Fact]
    public async Task FacturX_PlusExtraAttachment_BothInAfArray()
    {
        byte[] pdf = await RenderAsync(new PdfRenderOptions
        {
            FacturX = new PdfFacturXOptions { Xml = InvoiceXml },
            Attachments = [new PdfAttachment { FileName = "terms.pdf", MimeType = "application/pdf", Data = [0x25, 0x50] }]
        });
        string latin1 = Encoding.Latin1.GetString(pdf);
        Match af = Regex.Match(latin1, @"/AF \[ (\d+) 0 R (\d+) 0 R \]");
        Assert.True(af.Success, "Catalog /AF must list both Filespecs.");
        Assert.Contains("(factur-x.xml)", latin1, StringComparison.Ordinal);
        Assert.Contains("(terms.pdf)", latin1, StringComparison.Ordinal);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static byte[] ExtractEmbeddedFileBytes(byte[] pdf)
    {
        string latin1 = Encoding.Latin1.GetString(pdf);
        Match ef = Regex.Match(latin1, @"/EF << /F (\d+) 0 R");
        Assert.True(ef.Success, "Filespec /EF reference not found.");
        int efObjId = int.Parse(ef.Groups[1].Value, CultureInfo.InvariantCulture);
        return InflateZlib(ExtractObjectStream(pdf, efObjId));
    }

    private static byte[] ExtractObjectStream(byte[] pdf, int objectId)
    {
        byte[] header = Encoding.ASCII.GetBytes($"{objectId} 0 obj\n");
        int objPos = pdf.AsSpan().IndexOf(header);
        Assert.True(objPos >= 0, $"Object {objectId} not found in PDF.");

        byte[] streamMarker = "stream\n"u8.ToArray();
        int streamPos = pdf.AsSpan(objPos).IndexOf(streamMarker);
        Assert.True(streamPos >= 0, $"stream marker not found in object {objectId}.");
        int dataStart = objPos + streamPos + streamMarker.Length;

        byte[] endMarker = "\nendstream"u8.ToArray();
        int endPos = pdf.AsSpan(dataStart).IndexOf(endMarker);
        Assert.True(endPos >= 0, $"endstream marker not found in object {objectId}.");

        return pdf[dataStart..(dataStart + endPos)];
    }

    private static byte[] InflateZlib(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }
}
