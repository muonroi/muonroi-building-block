namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Pure-managed ISO 19005-2/-3/-4 (PDF/A-2b/-3b/-3u/-4/-4e/-4f), Factur-X 1.0,
/// ISO 14289-1/-2 (PDF/UA-1/-2) and ISO 15930-7 (PDF/X-4) conformance helper:
/// builds uncompressed XMP metadata packets and a structurally valid
/// ICC v2.1 sRGB OutputIntent profile with zero external assets or dependencies.
/// </summary>
internal static class PdfAConformanceHelper
{
    private static readonly Lazy<byte[]> SrgbIccProfileBytes = new(BuildMinimalSrgbIccProfile);

    internal static byte[] GetSrgbIccProfile() => SrgbIccProfileBytes.Value;

    internal static byte[] BuildXmpMetadata(
        PdfDocumentMetadata? metadata,
        string isoTimestamp,
        bool includePdfA2b = true,
        bool includePdfUa1 = false) =>
        BuildXmpMetadata(
            metadata, isoTimestamp,
            includePdfA2b ? PdfAConformance.PdfA2b : PdfAConformance.None,
            includePdfUa1, facturX: null);

    internal static byte[] BuildXmpMetadata(
        PdfDocumentMetadata? metadata,
        string isoTimestamp,
        PdfAConformance conformance,
        bool includePdfUa1 = false,
        PdfFacturXOptions? facturX = null) =>
        BuildXmpMetadata(
            metadata, isoTimestamp, conformance,
            includePdfUa1 ? PdfUaConformance.PdfUa1 : PdfUaConformance.None,
            PdfXConformance.None, facturX);

    internal static byte[] BuildXmpMetadata(
        PdfDocumentMetadata? metadata,
        string isoTimestamp,
        PdfAConformance conformance,
        PdfUaConformance uaConformance,
        PdfXConformance xConformance = PdfXConformance.None,
        PdfFacturXOptions? facturX = null)
    {
        bool includePdfA = conformance != PdfAConformance.None;
        bool includePdfUa = uaConformance != PdfUaConformance.None;
        bool includePdfX = xConformance != PdfXConformance.None;
        // ISO 19005-4 §6.7.3: part 4 + rev 2020; conformance letter only for
        // the E/F extensions — a base PDF/A-4 file must not carry one.
        (string pdfaPart, string pdfaLevel, string pdfaRev) = conformance switch
        {
            PdfAConformance.PdfA2b => ("2", "B", string.Empty),
            PdfAConformance.PdfA3b => ("3", "B", string.Empty),
            PdfAConformance.PdfA3u => ("3", "U", string.Empty),
            PdfAConformance.PdfA4 => ("4", string.Empty, "2020"),
            PdfAConformance.PdfA4e => ("4", "E", "2020"),
            PdfAConformance.PdfA4f => ("4", "F", "2020"),
            _ => (string.Empty, string.Empty, string.Empty)
        };
        string rawTitle = metadata?.Title ?? string.Empty;
        if (includePdfUa && string.IsNullOrWhiteSpace(rawTitle))
            rawTitle = "Document";

        string title = EscapeXml(rawTitle);
        string author = EscapeXml(metadata?.Author ?? string.Empty);
        string subject = EscapeXml(metadata?.Subject ?? string.Empty);
        string keywords = EscapeXml(metadata?.Keywords ?? string.Empty);
        string creator = EscapeXml(metadata?.Creator ?? "Muonroi.Pdf");
        string timestamp = EscapeXml(isoTimestamp);

        var sb = new StringBuilder(1024);
        sb.Append("<?xpacket begin=\"").Append('\uFEFF').Append("\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>\n");
        sb.Append("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">\n");
        sb.Append("  <rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">\n");
        sb.Append("    <rdf:Description rdf:about=\"\"");
        if (includePdfA)
            sb.Append("\n        xmlns:pdfaid=\"http://www.aiim.org/pdfa/ns/id/\"");
        if (includePdfUa)
            sb.Append("\n        xmlns:pdfuaid=\"http://www.aiim.org/pdfua/ns/id/\"");
        if (includePdfX)
            sb.Append("\n        xmlns:pdfxid=\"http://www.npes.org/pdfx/ns/id/\"");
        sb.Append("\n        xmlns:dc=\"http://purl.org/dc/elements/1.1/\"");
        sb.Append("\n        xmlns:pdf=\"http://ns.adobe.com/pdf/1.3/\"");
        sb.Append("\n        xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\">\n");

        if (includePdfA)
        {
            sb.Append("      <pdfaid:part>").Append(pdfaPart).Append("</pdfaid:part>\n");
            if (pdfaRev.Length > 0)
                sb.Append("      <pdfaid:rev>").Append(pdfaRev).Append("</pdfaid:rev>\n");
            if (pdfaLevel.Length > 0)
                sb.Append("      <pdfaid:conformance>").Append(pdfaLevel).Append("</pdfaid:conformance>\n");
        }

        if (uaConformance == PdfUaConformance.PdfUa1)
        {
            sb.Append("      <pdfuaid:part>1</pdfuaid:part>\n");
        }
        else if (uaConformance == PdfUaConformance.PdfUa2)
        {
            // ISO 14289-2:2024 Clause 5: part 2 + four-digit revision year.
            sb.Append("      <pdfuaid:part>2</pdfuaid:part>\n");
            sb.Append("      <pdfuaid:rev>2024</pdfuaid:rev>\n");
        }

        if (includePdfX)
        {
            sb.Append("      <pdfxid:GTS_PDFXVersion>PDF/X-4:2010</pdfxid:GTS_PDFXVersion>\n");
        }

        sb.Append("      <dc:format>application/pdf</dc:format>\n");
        sb.Append("      <dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">").Append(title).Append("</rdf:li></rdf:Alt></dc:title>\n");
        sb.Append("      <dc:creator><rdf:Seq><rdf:li>").Append(author).Append("</rdf:li></rdf:Seq></dc:creator>\n");
        sb.Append("      <dc:description><rdf:Alt><rdf:li xml:lang=\"x-default\">").Append(subject).Append("</rdf:li></rdf:Alt></dc:description>\n");
        sb.Append("      <pdf:Keywords>").Append(keywords).Append("</pdf:Keywords>\n");
        sb.Append("      <pdf:Producer>Muonroi.Pdf</pdf:Producer>\n");
        sb.Append("      <xmp:CreatorTool>").Append(creator).Append("</xmp:CreatorTool>\n");
        sb.Append("      <xmp:CreateDate>").Append(timestamp).Append("</xmp:CreateDate>\n");
        sb.Append("      <xmp:ModifyDate>").Append(timestamp).Append("</xmp:ModifyDate>\n");
        sb.Append("    </rdf:Description>\n");
        if (includePdfX)
            AppendPdfXXmpExtensionSchema(sb);
        if (facturX is not null)
            AppendFacturXXmp(sb, facturX);
        sb.Append("  </rdf:RDF>\n");
        sb.Append("</x:xmpmeta>\n");
        sb.Append("<?xpacket end=\"w\"?>");

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>
    /// PDF/X identification uses the custom <c>pdfxid</c> XMP schema
    /// (<c>http://www.npes.org/pdfx/ns/id/</c>); ISO 15930-7 requires the
    /// <c>pdfaExtension:schemas</c> description of that schema, mirroring the
    /// Factur-X extension-schema pattern below.
    /// </summary>
    private static void AppendPdfXXmpExtensionSchema(StringBuilder sb)
    {
        sb.Append("    <rdf:Description rdf:about=\"\"\n");
        sb.Append("        xmlns:pdfaExtension=\"http://www.aiim.org/pdfa/ns/extension/\"\n");
        sb.Append("        xmlns:pdfaSchema=\"http://www.aiim.org/pdfa/ns/schema#\"\n");
        sb.Append("        xmlns:pdfaProperty=\"http://www.aiim.org/pdfa/ns/property#\">\n");
        sb.Append("      <pdfaExtension:schemas>\n");
        sb.Append("        <rdf:Bag>\n");
        sb.Append("          <rdf:li rdf:parseType=\"Resource\">\n");
        sb.Append("            <pdfaSchema:schema>PDF/X ID Schema</pdfaSchema:schema>\n");
        sb.Append("            <pdfaSchema:namespaceURI>http://www.npes.org/pdfx/ns/id/</pdfaSchema:namespaceURI>\n");
        sb.Append("            <pdfaSchema:prefix>pdfxid</pdfaSchema:prefix>\n");
        sb.Append("            <pdfaSchema:property>\n");
        sb.Append("              <rdf:Seq>\n");
        sb.Append("                <rdf:li rdf:parseType=\"Resource\">\n");
        sb.Append("                  <pdfaProperty:name>GTS_PDFXVersion</pdfaProperty:name>\n");
        sb.Append("                  <pdfaProperty:valueType>Text</pdfaProperty:valueType>\n");
        sb.Append("                  <pdfaProperty:category>internal</pdfaProperty:category>\n");
        sb.Append("                  <pdfaProperty:description>PDF/X version identifier, e.g. PDF/X-4:2010</pdfaProperty:description>\n");
        sb.Append("                </rdf:li>\n");
        sb.Append("              </rdf:Seq>\n");
        sb.Append("            </pdfaSchema:property>\n");
        sb.Append("          </rdf:li>\n");
        sb.Append("        </rdf:Bag>\n");
        sb.Append("      </pdfaExtension:schemas>\n");
        sb.Append("    </rdf:Description>\n");
    }

    /// <summary>
    /// Factur-X 1.0 XMP: the <c>fx:</c> identification properties plus the
    /// <c>pdfaExtension:schemas</c> declaration ISO 19005-3 requires for custom
    /// XMP schemas (namespace <c>urn:factur-x:pdfa:CrossIndustryDocument:invoice:1p0#</c>).
    /// </summary>
    private static void AppendFacturXXmp(StringBuilder sb, PdfFacturXOptions facturX)
    {
        string level = PdfEmbeddedFilesBuilder.FacturXConformanceLevel(facturX.Profile);
        string version = EscapeXml(facturX.Version.Trim());

        sb.Append("    <rdf:Description rdf:about=\"\"\n");
        sb.Append("        xmlns:fx=\"urn:factur-x:pdfa:CrossIndustryDocument:invoice:1p0#\">\n");
        sb.Append("      <fx:DocumentType>INVOICE</fx:DocumentType>\n");
        sb.Append("      <fx:DocumentFileName>factur-x.xml</fx:DocumentFileName>\n");
        sb.Append("      <fx:Version>").Append(version).Append("</fx:Version>\n");
        sb.Append("      <fx:ConformanceLevel>").Append(level).Append("</fx:ConformanceLevel>\n");
        sb.Append("    </rdf:Description>\n");

        sb.Append("    <rdf:Description rdf:about=\"\"\n");
        sb.Append("        xmlns:pdfaExtension=\"http://www.aiim.org/pdfa/ns/extension/\"\n");
        sb.Append("        xmlns:pdfaSchema=\"http://www.aiim.org/pdfa/ns/schema#\"\n");
        sb.Append("        xmlns:pdfaProperty=\"http://www.aiim.org/pdfa/ns/property#\">\n");
        sb.Append("      <pdfaExtension:schemas>\n");
        sb.Append("        <rdf:Bag>\n");
        sb.Append("          <rdf:li rdf:parseType=\"Resource\">\n");
        sb.Append("            <pdfaSchema:schema>ZUGFeRD PDFA Extension Schema</pdfaSchema:schema>\n");
        sb.Append("            <pdfaSchema:namespaceURI>urn:factur-x:pdfa:CrossIndustryDocument:invoice:1p0#</pdfaSchema:namespaceURI>\n");
        sb.Append("            <pdfaSchema:prefix>fx</pdfaSchema:prefix>\n");
        sb.Append("            <pdfaSchema:property>\n");
        sb.Append("              <rdf:Seq>\n");
        AppendFacturXProperty(sb, "DocumentType", "INVOICE or CREDITNOTE");
        AppendFacturXProperty(sb, "DocumentFileName", "name of the embedded XML invoice file");
        AppendFacturXProperty(sb, "Version", "Factur-X specification version");
        AppendFacturXProperty(sb, "ConformanceLevel", "Factur-X profile of the embedded XML invoice");
        sb.Append("              </rdf:Seq>\n");
        sb.Append("            </pdfaSchema:property>\n");
        sb.Append("          </rdf:li>\n");
        sb.Append("        </rdf:Bag>\n");
        sb.Append("      </pdfaExtension:schemas>\n");
        sb.Append("    </rdf:Description>\n");
    }

    private static void AppendFacturXProperty(StringBuilder sb, string name, string description)
    {
        sb.Append("                <rdf:li rdf:parseType=\"Resource\">\n");
        sb.Append("                  <pdfaProperty:name>").Append(name).Append("</pdfaProperty:name>\n");
        sb.Append("                  <pdfaProperty:valueType>Text</pdfaProperty:valueType>\n");
        sb.Append("                  <pdfaProperty:category>external</pdfaProperty:category>\n");
        sb.Append("                  <pdfaProperty:description>").Append(description).Append("</pdfaProperty:description>\n");
        sb.Append("                </rdf:li>\n");
    }

    /// <summary>
    /// Synthesizes a compact, spec-compliant ICC v2.1 sRGB display profile (D50 PCS, sRGB primaries,
    /// gamma 2.2 TRC) for the PDF/A-2b <c>/OutputIntents</c> <c>/DestOutputProfile</c> stream.
    /// </summary>
    private static byte[] BuildMinimalSrgbIccProfile()
    {
        // Build standard ICC v2.1 tags: desc, cprt, wtpt, rXYZ, gXYZ, bXYZ, rTRC, gTRC, bTRC.
        byte[] descTag = BuildTextDescriptionTag("sRGB IEC61966-2.1");
        byte[] cprtTag = BuildTextTag("Public Domain");
        byte[] wtptTag = BuildXyzTag(0.9642, 1.0000, 0.8249); // D50 white point
        byte[] rXyzTag = BuildXyzTag(0.4361, 0.2225, 0.0139);
        byte[] gXyzTag = BuildXyzTag(0.3851, 0.7169, 0.0971);
        byte[] bXyzTag = BuildXyzTag(0.1431, 0.0606, 0.7141);
        byte[] trcTag  = BuildGammaCurveTag(2.2); // shared by rTRC, gTRC, bTRC

        (string Tag, byte[] Data)[] uniqueTags =
        [
            ("desc", descTag),
            ("cprt", cprtTag),
            ("wtpt", wtptTag),
            ("rXYZ", rXyzTag),
            ("gXYZ", gXyzTag),
            ("bXYZ", bXyzTag),
            ("rTRC", trcTag),
        ];

        const int tagCount = 9; // desc, cprt, wtpt, rXYZ, gXYZ, bXYZ, rTRC, gTRC, bTRC
        int headerAndTableSize = 128 + 4 + tagCount * 12;

        // Compute offsets (4-byte aligned)
        var offsets = new Dictionary<string, (int Offset, int Length)>(StringComparer.Ordinal);
        int cur = headerAndTableSize;
        foreach (var (tag, data) in uniqueTags)
        {
            offsets[tag] = (cur, data.Length);
            cur += (data.Length + 3) & ~3;
        }
        offsets["gTRC"] = offsets["rTRC"];
        offsets["bTRC"] = offsets["rTRC"];

        int totalSize = cur;
        byte[] profile = new byte[totalSize];

        // 128-byte ICC v2.1 header
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(0, 4), (uint)totalSize);
        profile[8] = 2; profile[9] = 0x10; // version 2.1.0.0
        "mntr"u8.CopyTo(profile.AsSpan(12, 4)); // Display device profile
        "RGB "u8.CopyTo(profile.AsSpan(16, 4)); // Color space: RGB
        "XYZ "u8.CopyTo(profile.AsSpan(20, 4)); // PCS: XYZ
        // Date/time: 2000-01-01 00:00:00 (deterministic)
        BinaryPrimitives.WriteUInt16BigEndian(profile.AsSpan(24, 2), 2000);
        BinaryPrimitives.WriteUInt16BigEndian(profile.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(profile.AsSpan(28, 2), 1);
        "acsp"u8.CopyTo(profile.AsSpan(36, 4)); // Profile file signature
        // PCS illuminant D50 (s15Fixed16Number)
        BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(68, 4), ToS15Fixed16(0.9642));
        BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(72, 4), ToS15Fixed16(1.0000));
        BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(76, 4), ToS15Fixed16(0.8249));

        // Tag table
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(128, 4), tagCount);
        string[] orderedTags = ["desc", "cprt", "wtpt", "rXYZ", "gXYZ", "bXYZ", "rTRC", "gTRC", "bTRC"];
        for (int i = 0; i < orderedTags.Length; i++)
        {
            int entryOff = 132 + i * 12;
            Encoding.ASCII.GetBytes(orderedTags[i]).CopyTo(profile.AsSpan(entryOff, 4));
            var (off, len) = offsets[orderedTags[i]];
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(entryOff + 4, 4), (uint)off);
            BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(entryOff + 8, 4), (uint)len);
        }

        // Write tag payloads
        foreach (var (tag, data) in uniqueTags)
            data.CopyTo(profile.AsSpan(offsets[tag].Offset));

        return profile;
    }

    private static byte[] BuildTextDescriptionTag(string text)
    {
        byte[] ascii = Encoding.ASCII.GetBytes(text);
        int asciiLen = ascii.Length + 1; // null-terminated
        byte[] buf = new byte[12 + asciiLen + 8 + 67];
        "desc"u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), (uint)asciiLen);
        ascii.CopyTo(buf.AsSpan(12));
        return buf;
    }

    private static byte[] BuildTextTag(string text)
    {
        byte[] ascii = Encoding.ASCII.GetBytes(text);
        byte[] buf = new byte[8 + ascii.Length + 1];
        "text"u8.CopyTo(buf.AsSpan(0, 4));
        ascii.CopyTo(buf.AsSpan(8));
        return buf;
    }

    private static byte[] BuildXyzTag(double x, double y, double z)
    {
        byte[] buf = new byte[20];
        "XYZ "u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(8, 4), ToS15Fixed16(x));
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(12, 4), ToS15Fixed16(y));
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(16, 4), ToS15Fixed16(z));
        return buf;
    }

    private static byte[] BuildGammaCurveTag(double gamma)
    {
        byte[] buf = new byte[14];
        "curv"u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), 1); // count=1 -> u8Fixed8 gamma
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), (ushort)Math.Round(gamma * 256.0));
        return buf;
    }

    private static int ToS15Fixed16(double value) => (int)Math.Round(value * 65536.0);

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;")
             .Replace("<", "&lt;")
             .Replace(">", "&gt;")
             .Replace("\"", "&quot;")
             .Replace("'", "&apos;");
}
