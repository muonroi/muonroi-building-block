using System.Xml;

namespace Muonroi.Pdf.Internal.Export;

/// <summary>
/// Minimal OPC (Open Packaging Conventions) writer on BCL primitives only:
/// <see cref="ZipArchive"/> for the container, <see cref="XmlWriter"/> for parts.
/// Shared by the .xlsx and .docx exporters.
/// </summary>
internal sealed class OpenXmlPackage : IDisposable
{
    internal const string ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    internal const string PackageRelsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    internal const string OfficeRelsNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    internal const string CorePropsNs = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    internal const string DcNs = "http://purl.org/dc/elements/1.1/";
    internal const string DcTermsNs = "http://purl.org/dc/terms/";
    internal const string XsiNs = "http://www.w3.org/2001/XMLSchema-instance";
    internal const string ExtendedPropsNs = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
    internal const string SpreadsheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    internal const string WordprocessingNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    private readonly ZipArchive _zip;

    internal OpenXmlPackage(Stream destination)
    {
        // leaveOpen: the destination stream is caller-owned.
        _zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
    }

    /// <summary>Writes one XML part. The callback receives a writer positioned at the root.</summary>
    internal void WritePart(string path, Action<XmlWriter> write)
    {
        ZipArchiveEntry entry = _zip.CreateEntry(path, CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = false,
            OmitXmlDeclaration = false,
        };
        using XmlWriter writer = XmlWriter.Create(stream, settings);
        writer.WriteStartDocument(standalone: true);
        write(writer);
        writer.WriteEndDocument();
    }

    internal void WriteContentTypes(IReadOnlyList<(string PartName, string ContentType)> overrides)
    {
        WritePart("[Content_Types].xml", w =>
        {
            w.WriteStartElement("Types", ContentTypesNs);
            WriteDefault(w, "rels", "application/vnd.openxmlformats-package.relationships+xml");
            WriteDefault(w, "xml", "application/xml");
            foreach ((string partName, string contentType) in overrides)
            {
                w.WriteStartElement("Override", ContentTypesNs);
                w.WriteAttributeString("PartName", partName);
                w.WriteAttributeString("ContentType", contentType);
                w.WriteEndElement();
            }
            w.WriteEndElement();
        });

        static void WriteDefault(XmlWriter w, string extension, string contentType)
        {
            w.WriteStartElement("Default", ContentTypesNs);
            w.WriteAttributeString("Extension", extension);
            w.WriteAttributeString("ContentType", contentType);
            w.WriteEndElement();
        }
    }

    internal void WriteRelationships(
        string path, IReadOnlyList<(string Id, string Type, string Target)> relationships)
    {
        WritePart(path, w =>
        {
            w.WriteStartElement("Relationships", PackageRelsNs);
            foreach ((string id, string type, string target) in relationships)
            {
                w.WriteStartElement("Relationship", PackageRelsNs);
                w.WriteAttributeString("Id", id);
                w.WriteAttributeString("Type", type);
                w.WriteAttributeString("Target", target);
                w.WriteEndElement();
            }
            w.WriteEndElement();
        });
    }

    internal void WriteCoreProperties(string? title)
    {
        string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        WritePart("docProps/core.xml", w =>
        {
            w.WriteStartElement("cp", "coreProperties", CorePropsNs);
            w.WriteAttributeString("xmlns", "dc", null, DcNs);
            w.WriteAttributeString("xmlns", "dcterms", null, DcTermsNs);
            w.WriteAttributeString("xmlns", "xsi", null, XsiNs);
            if (!string.IsNullOrWhiteSpace(title))
                w.WriteElementString("dc", "title", DcNs, title);
            w.WriteElementString("dc", "creator", DcNs, "Muonroi");
            w.WriteElementString("cp", "lastModifiedBy", CorePropsNs, "Muonroi");
            WriteDate(w, "created", now);
            WriteDate(w, "modified", now);
            w.WriteEndElement();
        });

        static void WriteDate(XmlWriter w, string name, string value)
        {
            w.WriteStartElement("dcterms", name, DcTermsNs);
            w.WriteAttributeString("xsi", "type", XsiNs, "dcterms:W3CDTF");
            w.WriteString(value);
            w.WriteEndElement();
        }
    }

    internal void WriteAppProperties(string application)
    {
        WritePart("docProps/app.xml", w =>
        {
            w.WriteStartElement("Properties", ExtendedPropsNs);
            w.WriteElementString("Application", ExtendedPropsNs, application);
            w.WriteEndElement();
        });
    }

    public void Dispose() => _zip.Dispose();
}
