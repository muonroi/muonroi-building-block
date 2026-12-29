namespace Muonroi.Pdf.Abstractions;

/// <summary>
/// ISO 32000-2 §7.11.3 <c>/AFRelationship</c> value describing how an embedded
/// file (associated file) relates to the PDF document that carries it.
/// </summary>
public enum PdfAttachmentRelationship
{
    /// <summary>The embedded file is the original source from which the PDF was produced (<c>/Source</c>).</summary>
    Source = 0,

    /// <summary>The embedded file contains data that is displayed or summarized by the PDF (<c>/Data</c>).</summary>
    Data = 1,

    /// <summary>The embedded file is an alternative representation of the PDF content (<c>/Alternative</c>).</summary>
    Alternative = 2,

    /// <summary>The embedded file supplements the PDF content (<c>/Supplement</c>).</summary>
    Supplement = 3,

    /// <summary>The relationship is not specified (<c>/Unspecified</c>).</summary>
    Unspecified = 4
}

/// <summary>
/// A caller-supplied file embedded in the PDF as an associated file
/// (<c>/Type /Filespec</c> + <c>/EmbeddedFile</c> stream, catalog <c>/AF</c> array and
/// <c>/Names /EmbeddedFiles</c> name tree). Embedding arbitrary files requires
/// <see cref="PdfAConformance.PdfA3b"/>/<see cref="PdfAConformance.PdfA3u"/> (ISO 19005-3)
/// or no PDF/A conformance claim; <see cref="PdfAConformance.PdfA2b"/> rejects attachments
/// because ISO 19005-2 only permits embedded files that are themselves PDF/A-2 conformant.
/// </summary>
/// <remarks>
/// Limits enforced by the writer (typed <see cref="Exceptions.PdfFormatException"/> /
/// <see cref="Exceptions.PdfInputLimitException"/> on violation): at most 32 attachments,
/// at most 32 MiB per file and 64 MiB in total. <see cref="FileName"/> is sanitized to its
/// final path component (directory parts and control characters are stripped) and must be
/// unique within the document (case-insensitive).
/// </remarks>
public sealed record PdfAttachment
{
    /// <summary>File name shown to readers (e.g. <c>"invoice.xml"</c>). Directory parts are stripped.</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>
    /// MIME type written as the embedded-file stream <c>/Subtype</c> (e.g. <c>"text/xml"</c>).
    /// Null/empty defaults to <c>"application/octet-stream"</c>.
    /// </summary>
    public string? MimeType { get; init; }

    /// <summary>Optional human-readable description (<c>/Desc</c> in the file specification).</summary>
    public string? Description { get; init; }

    /// <summary>Relationship of this file to the document. Default <see cref="PdfAttachmentRelationship.Supplement"/>.</summary>
    public PdfAttachmentRelationship Relationship { get; init; } = PdfAttachmentRelationship.Supplement;

    /// <summary>Raw file bytes. Stored FlateDecode-compressed; readers recover them byte-for-byte.</summary>
    public byte[] Data { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// Factur-X 1.0 / ZUGFeRD 2.x invoice profile, written to XMP as
/// <c>fx:ConformanceLevel</c> using the exact profile names mandated by the specification.
/// </summary>
public enum PdfFacturXProfile
{
    /// <summary>Header-only profile; XMP value <c>MINIMUM</c>.</summary>
    Minimum = 0,

    /// <summary>Header + VAT breakdown, no invoice lines; XMP value <c>BASIC WL</c>.</summary>
    BasicWl = 1,

    /// <summary>EN 16931 subset with invoice lines; XMP value <c>BASIC</c>.</summary>
    Basic = 2,

    /// <summary>Full EN 16931 semantic model; XMP value <c>EN 16931</c>.</summary>
    En16931 = 3,

    /// <summary>EN 16931 superset with Factur-X extensions; XMP value <c>EXTENDED</c>.</summary>
    Extended = 4
}

/// <summary>
/// Factur-X 1.0 / ZUGFeRD 2.x hybrid e-invoice packaging: the caller-supplied UN/CEFACT
/// Cross Industry Invoice XML is embedded as <c>factur-x.xml</c>
/// (<c>/AFRelationship /Alternative</c>, MIME <c>text/xml</c>) in a PDF/A-3 document whose
/// XMP metadata declares the <c>fx:</c> extension schema
/// (<c>urn:factur-x:pdfa:CrossIndustryDocument:invoice:1p0#</c>) including the
/// <c>pdfaExtension:schemas</c> description required by ISO 19005-3.
/// </summary>
/// <remarks>
/// Contract: the caller generates the invoice XML (this library does not generate or
/// schematron-validate EN 16931 content); the writer only checks that <see cref="Xml"/>
/// is non-empty, at most 32 MiB, and well-formed XML. The declared <see cref="Profile"/>
/// must match the profile URN inside the XML
/// (<c>GuidelineSpecifiedDocumentContextParameter/ram:ID</c>) — receivers cross-check them.
/// Setting this option implies PDF/A-3: when <see cref="PdfRenderOptions.Conformance"/>
/// is <see cref="PdfAConformance.None"/> it is upgraded to
/// <see cref="PdfAConformance.PdfA3b"/>; <see cref="PdfAConformance.PdfA3b"/> and
/// <see cref="PdfAConformance.PdfA3u"/> are kept as-is;
/// <see cref="PdfAConformance.PdfA2b"/> is rejected with a typed exception.
/// Encryption is likewise rejected, as for every PDF/A level.
/// </remarks>
public sealed record PdfFacturXOptions
{
    /// <summary>UTF-8 encoded Cross Industry Invoice XML supplied by the caller.</summary>
    public byte[] Xml { get; init; } = Array.Empty<byte>();

    /// <summary>Declared Factur-X profile. Default <see cref="PdfFacturXProfile.En16931"/>.</summary>
    public PdfFacturXProfile Profile { get; init; } = PdfFacturXProfile.En16931;

    /// <summary>Factur-X specification version written as <c>fx:Version</c>. Default <c>"1.0"</c>.</summary>
    public string Version { get; init; } = "1.0";
}
