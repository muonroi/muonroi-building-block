namespace Muonroi.Pdf.Abstractions;

/// <summary>
/// ISO 32000-1 Table 22 user access permission flags for encrypted PDF documents.
/// </summary>
[Flags]
public enum PdfPermissions
{
    /// <summary>No optional permissions granted.</summary>
    None = 0,

    /// <summary>Bit 3: Print the document (possibly degraded).</summary>
    Print = 1 << 2,

    /// <summary>Bit 4: Modify document contents.</summary>
    ModifyContents = 1 << 3,

    /// <summary>Bit 5: Copy or extract text and graphics.</summary>
    CopyContents = 1 << 4,

    /// <summary>Bit 6: Add or modify text annotations and form fields.</summary>
    ModifyAnnotations = 1 << 5,

    /// <summary>Bit 9: Fill in existing interactive form fields.</summary>
    FillForms = 1 << 8,

    /// <summary>Bit 10: Extract text/graphics for accessibility.</summary>
    ExtractAccessibility = 1 << 9,

    /// <summary>Bit 11: Assemble document (insert, rotate, delete pages).</summary>
    Assemble = 1 << 10,

    /// <summary>Bit 12: Print at full high resolution.</summary>
    PrintHighQuality = 1 << 11,

    /// <summary>All standard user permissions granted.</summary>
    AllowAll = Print | ModifyContents | CopyContents | ModifyAnnotations
             | FillForms | ExtractAccessibility | Assemble | PrintHighQuality
}

/// <summary>
/// Password protection and permission settings for ISO 32000-1 AES-128 (V=4 R=4) PDF encryption.
/// </summary>
public sealed record PdfEncryptionOptions
{
    /// <summary>Optional user password required to open the PDF. Empty/null allows opening with restricted permissions.</summary>
    public string? UserPassword { get; init; }

    /// <summary>Optional owner password granting full permissions. Defaults to <see cref="UserPassword"/> when omitted.</summary>
    public string? OwnerPassword { get; init; }

    /// <summary>User access permissions enforced when opened with the user password.</summary>
    public PdfPermissions Permissions { get; init; } = PdfPermissions.Print | PdfPermissions.PrintHighQuality | PdfPermissions.ExtractAccessibility;
}

/// <summary>
/// Archival PDF/A conformance level.
/// </summary>
public enum PdfAConformance
{
    /// <summary>Standard PDF 1.7 output (default).</summary>
    None = 0,

    /// <summary>ISO 19005-2 (PDF/A-2b): XMP metadata, sRGB OutputIntent ICC profile, embedded subset fonts, no encryption.</summary>
    PdfA2b = 1
}

/// <summary>
/// Document-level metadata written to both the PDF <c>/Info</c> dictionary and XMP metadata stream (when PDF/A is enabled).
/// </summary>
public sealed record PdfDocumentMetadata
{
    /// <summary>Document title.</summary>
    public string? Title { get; init; }

    /// <summary>Document author / creator person or organization.</summary>
    public string? Author { get; init; }

    /// <summary>Document subject or description.</summary>
    public string? Subject { get; init; }

    /// <summary>Comma-separated keywords.</summary>
    public string? Keywords { get; init; }

    /// <summary>Originating application / creator tool name.</summary>
    public string? Creator { get; init; }

    /// <summary>BCP-47 document language tag (e.g. "vi-VN", "en-US").</summary>
    public string? Language { get; init; }
}

/// <summary>
/// Cryptographic signing options for PAdES-B (<c>ETSI.CAdES.detached</c>) or PKCS#7 (<c>adbe.pkcs7.detached</c>) PDF signatures.
/// </summary>
public sealed record PdfSignatureOptions
{
    /// <summary>PKCS#12 / PFX certificate bytes containing the signing certificate and private key (RSA or ECDSA).</summary>
    public byte[] CertificatePfxBytes { get; init; } = Array.Empty<byte>();

    /// <summary>Optional password protecting <see cref="CertificatePfxBytes"/>.</summary>
    public string? CertificatePassword { get; init; }

    /// <summary>Signature form field name. Default: <c>"Signature1"</c>.</summary>
    public string FieldName { get; init; } = "Signature1";

    /// <summary>Optional reason for signing (e.g. "Approved invoice").</summary>
    public string? Reason { get; init; }

    /// <summary>Optional signing location (e.g. "Ho Chi Minh City, VN").</summary>
    public string? Location { get; init; }

    /// <summary>Optional signer contact information.</summary>
    public string? ContactInfo { get; init; }

    /// <summary>
    /// When <see langword="true"/> (default), emits <c>/SubFilter /ETSI.CAdES.detached</c> with PAdES-B
    /// ESS <c>signing-certificate-v2</c> attribute. When <see langword="false"/>, emits <c>/adbe.pkcs7.detached</c>.
    /// </summary>
    public bool UseCadesDetached { get; init; } = true;
}
