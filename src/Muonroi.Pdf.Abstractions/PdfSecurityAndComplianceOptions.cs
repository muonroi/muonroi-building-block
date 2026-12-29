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
/// Supported ISO 32000 PDF encryption algorithms.
/// </summary>
public enum PdfEncryptionAlgorithm
{
    /// <summary>ISO 32000-1 V=4 R=4 AES-128-CBC (<c>/CFM /AESV2</c>).</summary>
    Aes128 = 0,

    /// <summary>ISO 32000-2 V=5 R=6 AES-256-CBC (<c>/CFM /AESV3</c>) with SHA-256/384/512 Algorithm 2.B key derivation.</summary>
    Aes256 = 1
}

/// <summary>
/// Password protection and permission settings for ISO 32000-1 AES-128 (V=4 R=4) or ISO 32000-2 AES-256 (V=5 R=6) PDF encryption.
/// </summary>
public sealed record PdfEncryptionOptions
{
    /// <summary>Encryption cipher and revision. Default: <see cref="PdfEncryptionAlgorithm.Aes128"/>.</summary>
    public PdfEncryptionAlgorithm Algorithm { get; init; } = PdfEncryptionAlgorithm.Aes128;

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
    PdfA2b = 1,

    /// <summary>
    /// ISO 19005-3 (PDF/A-3b): like <see cref="PdfA2b"/> plus arbitrary embedded associated
    /// files (<see cref="PdfRenderOptions.Attachments"/> / Factur-X). XMP declares
    /// <c>pdfaid:part=3</c>, <c>pdfaid:conformance=B</c>.
    /// </summary>
    PdfA3b = 2,

    /// <summary>
    /// ISO 19005-3 (PDF/A-3u): like <see cref="PdfA3b"/> with Unicode mapping
    /// (<c>/ToUnicode</c> CMaps, always emitted by this writer) for all text.
    /// XMP declares <c>pdfaid:part=3</c>, <c>pdfaid:conformance=U</c>.
    /// </summary>
    PdfA3u = 3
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
/// Pluggable RFC 3161 Time-Stamp Authority (TSA) token provider for PAdES-T signatures.
/// </summary>
public interface IPdfTsaTokenProvider
{
    /// <summary>
    /// Requests a DER-encoded RFC 3161 <c>TimeStampToken</c> (<c>ContentInfo</c> wrapping <c>SignedData</c>)
    /// for the supplied SHA-256 signature digest.
    /// </summary>
    byte[] GetTimeStampToken(byte[] signatureSha256Digest);
}

/// <summary>
/// RFC 3161 timestamping configuration for PAdES-T (<c>id-aa-signatureTimeStampToken</c>).
/// </summary>
public sealed record PdfTimestampOptions
{
    /// <summary>HTTP/HTTPS URL of an RFC 3161 Time-Stamp Authority (TSA) endpoint.</summary>
    public string? TsaUrl { get; init; }

    /// <summary>Optional HTTP Basic Auth username for the TSA endpoint.</summary>
    public string? Username { get; init; }

    /// <summary>Optional HTTP Basic Auth password for the TSA endpoint.</summary>
    public string? Password { get; init; }

    /// <summary>HTTP request timeout in milliseconds. Default: 10,000 ms.</summary>
    public int TimeoutMilliseconds { get; init; } = 10_000;

    /// <summary>Optional custom/offline TSA token provider (takes precedence over <see cref="TsaUrl"/>).</summary>
    public IPdfTsaTokenProvider? CustomProvider { get; init; }

    /// <summary>Optional async TSA token provider (takes precedence over <see cref="CustomProvider"/> and <see cref="TsaUrl"/>).</summary>
    public IPdfAsyncTsaTokenProvider? AsyncCustomProvider { get; init; }

    /// <summary>Optional caller-supplied HTTP client for the TSA request (custom handler/proxy).</summary>
    public System.Net.Http.HttpClient? HttpClient { get; init; }
}

/// <summary>
/// Long-Term Validation (LTV / PAdES-LT) revocation and chain artifacts embedded in the PDF Document Security Store (<c>/DSS</c>).
/// </summary>
public sealed record PdfLtvValidationData
{
    /// <summary>Additional DER-encoded X.509 certificates (intermediate / root / TSA chain) to embed in <c>/DSS /Certs</c> and CMS.</summary>
    public IReadOnlyList<byte[]> ExtraCertificates { get; init; } = Array.Empty<byte[]>();

    /// <summary>DER-encoded RFC 6960 OCSP responses to embed in <c>/DSS /OCSPs</c>.</summary>
    public IReadOnlyList<byte[]> OcspResponses { get; init; } = Array.Empty<byte[]>();

    /// <summary>DER-encoded X.509 CRLs to embed in <c>/DSS /CRLs</c>.</summary>
    public IReadOnlyList<byte[]> Crls { get; init; } = Array.Empty<byte[]>();
}

/// <summary>
/// Visual appearance stamp rectangle and display options for a visible PDF digital signature widget.
/// Coordinates are in PDF points (origin top-left of page, matching layout coordinates).
/// </summary>
public sealed record PdfSignatureAppearance
{
    /// <summary>Zero-based page index where the signature box is placed. Default: 0 (first page).</summary>
    public int PageIndex { get; init; }

    /// <summary>Left offset in points from page left edge.</summary>
    public float X { get; init; } = 36f;

    /// <summary>Top offset in points from page top edge.</summary>
    public float Y { get; init; } = 36f;

    /// <summary>Stamp box width in points. Default: 210 pt.</summary>
    public float Width { get; init; } = 210f;

    /// <summary>Stamp box height in points. Default: 64 pt.</summary>
    public float Height { get; init; } = 64f;

    /// <summary>Optional header title printed at the top of the signature stamp (e.g. "Digitally Signed").</summary>
    public string Title { get; init; } = "Digitally Signed";

    /// <summary>Optional hex accent color for the stamp border/header (e.g. "#0c6b6b").</summary>
    public string AccentColor { get; init; } = "#0c6b6b";

    /// <summary>Show signer subject CN extracted from the certificate. Default: true.</summary>
    public bool ShowSignerName { get; init; } = true;

    /// <summary>Show signing reason when provided. Default: true.</summary>
    public bool ShowReason { get; init; } = true;

    /// <summary>Show signing location when provided. Default: true.</summary>
    public bool ShowLocation { get; init; } = true;

    /// <summary>Show UTC signing timestamp. Default: true.</summary>
    public bool ShowDate { get; init; } = true;

    /// <summary>Appearance preset. <see cref="PdfSignatureAppearancePreset.Vietnamese"/> renders red text with a green tick and Vietnamese labels.</summary>
    public PdfSignatureAppearancePreset Preset { get; init; } = PdfSignatureAppearancePreset.Default;

    /// <summary>
    /// Custom text lines replacing the generated title/detail lines when non-empty.
    /// Rendered with an embedded subset TrueType font (Identity-H): full Unicode.
    /// </summary>
    public IReadOnlyList<PdfSignatureTextLine>? TextLines { get; init; }

    /// <summary>Hex color for detail text (e.g. "#c00000"). Null uses the preset/default color.</summary>
    public string? TextColor { get; init; }

    /// <summary>Hex background color. Null uses the preset/default tint; "transparent" disables the fill.</summary>
    public string? BackgroundColor { get; init; }

    /// <summary>Hex border color. Null uses <see cref="AccentColor"/>; "transparent" disables the border.</summary>
    public string? BorderColor { get; init; }

    /// <summary>Show the check-mark tick badge. Null uses the preset default (shown).</summary>
    public bool? ShowTick { get; init; }

    /// <summary>Hex tick/badge color. Null uses the preset/default (accent, or green for the Vietnamese preset).</summary>
    public string? TickColor { get; init; }

    /// <summary>Tick/badge opacity 0..1. Default: 1.</summary>
    public float TickOpacity { get; init; } = 1f;

    /// <summary>Optional stamp image (PNG or JPEG bytes) drawn inside the stamp box.</summary>
    public byte[]? ImageBytes { get; init; }

    /// <summary>Stamp image opacity 0..1. Default: 1.</summary>
    public float ImageOpacity { get; init; } = 1f;

    /// <summary>
    /// Optional custom TrueType font bytes (.ttf) for appearance text, subset and
    /// embedded as Identity-H. Null uses the bundled Liberation Sans.
    /// </summary>
    public byte[]? FontBytes { get; init; }

    /// <summary>Creates the Vietnamese CA-style preset appearance (red text, green tick).</summary>
    public static PdfSignatureAppearance Vietnamese(
        int pageIndex = 0, float x = 36f, float y = 36f, float width = 230f, float height = 64f) =>
        new()
        {
            PageIndex = pageIndex,
            X = x,
            Y = y,
            Width = width,
            Height = height,
            Preset = PdfSignatureAppearancePreset.Vietnamese,
            Title = "Ký bởi",
            AccentColor = "#c00000",
            TextColor = "#c00000",
            TickColor = "#0a8a2a",
            BackgroundColor = "transparent",
            BorderColor = "transparent"
        };
}

/// <summary>
/// Output buffering and compression strategy for the owned PDF writer.
/// </summary>
public enum PdfWriterMode
{
    /// <summary>Standard buffered PDF 1.7 writer with classic xref table (default; deterministic golden compatibility).</summary>
    Buffered = 0,

    /// <summary>Low-memory streaming writer that flushes page content and large XObjects directly to the destination stream.</summary>
    Streaming = 1,

    /// <summary>PDF 1.5+ compressed object streams (<c>/ObjStm</c>) and cross-reference stream (<c>/XRef</c>) for minimal file size.</summary>
    CompressedObjectStreams = 2
}

/// <summary>
/// Cryptographic signing options for PAdES-B/T/LT (<c>ETSI.CAdES.detached</c>) or PKCS#7 (<c>adbe.pkcs7.detached</c>) PDF signatures.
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

    /// <summary>Optional visual stamp appearance on a page (when null, emits an invisible signature widget).</summary>
    public PdfSignatureAppearance? Appearance { get; init; }

    /// <summary>Optional RFC 3161 TSA timestamping settings to upgrade signature from PAdES-B to PAdES-T.</summary>
    public PdfTimestampOptions? Timestamp { get; init; }

    /// <summary>Optional LTV revocation &amp; chain data (<c>/DSS</c>) to upgrade signature to PAdES-LT.</summary>
    public PdfLtvValidationData? LtvValidationData { get; init; }

    /// <summary>
    /// External signer (HSM / cloud CA). When set, <see cref="CertificatePfxBytes"/> is not
    /// required; the chain comes from <see cref="IExternalSignature.CertificateChainDer"/>.
    /// </summary>
    public IExternalSignature? ExternalSignature { get; init; }

    /// <summary>
    /// DER certificate chain (signing certificate first) for the two-phase deferred flow
    /// (<c>PdfSigner.PrepareExternalSignatureAsync</c>) when no <see cref="ExternalSignature"/> is set.
    /// </summary>
    public IReadOnlyList<byte[]>? ExternalCertificateChainDer { get; init; }

    /// <summary>Additional DER chain certificates merged with the PFX chain (deduplicated).</summary>
    public IReadOnlyList<byte[]>? AdditionalChainCertificatesDer { get; init; }

    /// <summary>Digest algorithm for byte-range hash and CMS. Default: SHA-256.</summary>
    public PdfSignatureHashAlgorithm HashAlgorithm { get; init; } = PdfSignatureHashAlgorithm.Sha256;

    /// <summary>RSA padding (RSA keys only). Default: PKCS#1 v1.5.</summary>
    public PdfRsaSignaturePadding RsaPadding { get; init; } = PdfRsaSignaturePadding.Pkcs1;

    /// <summary>Reserved <c>/Contents</c> placeholder size in bytes (1024..1048576). Default: 16384.</summary>
    public int? ContentsPlaceholderBytes { get; init; }

    /// <summary>DocMDP certification level; only valid on the first signature. Default: none.</summary>
    public PdfCertificationLevel CertificationLevel { get; init; } = PdfCertificationLevel.None;

    /// <summary>Field-lock action applied after signing. Default: none (no lock) when <see cref="LockedFieldNames"/> is empty.</summary>
    public PdfFieldLockAction? FieldLockAction { get; init; }

    /// <summary>Field names for the signature field lock (see <see cref="FieldLockAction"/>).</summary>
    public IReadOnlyList<string>? LockedFieldNames { get; init; }

    /// <summary>
    /// Opt-in: fetch OCSP (AIA) / CRL (CDP) / issuer certificates online and embed them
    /// in the <c>/DSS</c> (PAdES-LT). Default: false — no network access.
    /// </summary>
    public bool FetchRevocationOnline { get; init; }

    /// <summary>Online revocation fetch settings (caps, timeout, HTTP client).</summary>
    public PdfRevocationFetchOptions? RevocationFetch { get; init; }

    /// <summary>Explicit signing time (UTC) embedded in CMS/appearance; null uses the current time.</summary>
    public DateTimeOffset? SigningTimeUtc { get; init; }
}
