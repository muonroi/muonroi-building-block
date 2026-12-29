using System.Net.Http;

namespace Muonroi.Pdf.Abstractions;

/// <summary>Digest algorithm used for the PDF byte-range hash and CMS signed attributes.</summary>
public enum PdfSignatureHashAlgorithm
{
    /// <summary>SHA-256 (default).</summary>
    Sha256 = 0,
    /// <summary>SHA-384.</summary>
    Sha384 = 1,
    /// <summary>SHA-512.</summary>
    Sha512 = 2
}

/// <summary>RSA signature padding for CMS SignerInfo (RSA keys only; ECDSA ignores this).</summary>
public enum PdfRsaSignaturePadding
{
    /// <summary>RSASSA-PKCS1-v1_5 (default).</summary>
    Pkcs1 = 0,
    /// <summary>RSASSA-PSS (RFC 4055 <c>id-RSASSA-PSS</c>, MGF1 with the same hash, salt length = hash length).</summary>
    Pss = 1
}

/// <summary>
/// DocMDP certification permission level (ISO 32000-1 §12.8.2.2). Certification is only
/// permitted on the first signature of a document.
/// </summary>
public enum PdfCertificationLevel
{
    /// <summary>Ordinary approval signature (default).</summary>
    None = 0,
    /// <summary>P=1: no changes to the document are permitted.</summary>
    NoChanges = 1,
    /// <summary>P=2: form filling and signing are permitted.</summary>
    FormFillAndSign = 2,
    /// <summary>P=3: form filling, signing and annotation are permitted.</summary>
    FormFillSignAndAnnotate = 3
}

/// <summary>How a signature field lock applies to <see cref="PdfSignatureOptions.LockedFieldNames"/>.</summary>
public enum PdfFieldLockAction
{
    /// <summary>Lock all fields in the document.</summary>
    All = 0,
    /// <summary>Lock only the named fields.</summary>
    Include = 1,
    /// <summary>Lock all fields except the named fields.</summary>
    Exclude = 2
}

/// <summary>Built-in visible-signature appearance presets.</summary>
public enum PdfSignatureAppearancePreset
{
    /// <summary>Default card: accent border/bar, check badge, dark text.</summary>
    Default = 0,
    /// <summary>
    /// Vietnamese CA-style stamp: red text, green tick, no card border
    /// (mirrors common VN e-signature stamps, e.g. "Ký bởi: … / Ngày ký: …").
    /// </summary>
    Vietnamese = 1
}

/// <summary>Horizontal alignment of a custom signature appearance text line.</summary>
public enum PdfSignatureTextAlignment
{
    /// <summary>Left aligned.</summary>
    Left = 0,
    /// <summary>Centered in the stamp box.</summary>
    Center = 1,
    /// <summary>Right aligned.</summary>
    Right = 2
}

/// <summary>
/// One custom text line in a visible signature appearance. When
/// <see cref="PdfSignatureAppearance.TextLines"/> is non-empty it replaces the
/// generated title/detail lines entirely. Text is rendered with an embedded
/// subset TrueType font (Identity-H), so full Unicode (Vietnamese) is preserved.
/// </summary>
public sealed record PdfSignatureTextLine
{
    /// <summary>Line text (Unicode).</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>Font size in points. Default: 8.</summary>
    public float FontSize { get; init; } = 8f;

    /// <summary>Hex text color (e.g. "#c00000"). Null uses the appearance text/accent color.</summary>
    public string? Color { get; init; }

    /// <summary>Render with the bold font face. Default: false.</summary>
    public bool Bold { get; init; }

    /// <summary>Line alignment. Default: left.</summary>
    public PdfSignatureTextAlignment Alignment { get; init; } = PdfSignatureTextAlignment.Left;
}

/// <summary>
/// External signing provider (HSM, smart card, cloud CA / remote signing service).
/// The library builds the CMS signed attributes; the provider returns the raw
/// signature value over them. This keeps the private key outside the process.
/// </summary>
public interface IExternalSignature
{
    /// <summary>
    /// DER-encoded X.509 certificate chain, signing certificate first, then
    /// intermediates/root. The signing certificate must carry the public key
    /// matching the external private key (RSA or ECDSA).
    /// </summary>
    IReadOnlyList<byte[]> CertificateChainDer { get; }

    /// <summary>
    /// Signs <paramref name="dataToSign"/> — the DER encoding of the CMS
    /// <c>SignedAttributes</c> SET — with <paramref name="hashAlgorithm"/> and
    /// <paramref name="rsaPadding"/> (RSA only), returning the raw signature
    /// value: RSASSA-PKCS1-v1_5 / RSASSA-PSS bytes for RSA, or an ASN.1 DER
    /// <c>ECDSA-Sig-Value</c> sequence for ECDSA. Providers whose API signs a
    /// pre-computed digest should hash <paramref name="dataToSign"/> with
    /// <paramref name="hashAlgorithm"/> first (see the two-phase
    /// <c>PdfSigner.PrepareExternalSignatureAsync</c> flow, which exposes that digest).
    /// </summary>
    Task<byte[]> SignAsync(
        ReadOnlyMemory<byte> dataToSign,
        PdfSignatureHashAlgorithm hashAlgorithm,
        PdfRsaSignaturePadding rsaPadding,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Async RFC 3161 TSA token provider (preferred over the synchronous
/// <see cref="IPdfTsaTokenProvider"/>; no thread is blocked waiting on the TSA).
/// </summary>
public interface IPdfAsyncTsaTokenProvider
{
    /// <summary>
    /// Requests a DER-encoded RFC 3161 <c>TimeStampToken</c> for the supplied
    /// message-imprint digest, hashed with <paramref name="hashAlgorithm"/>.
    /// </summary>
    Task<byte[]> GetTimeStampTokenAsync(
        ReadOnlyMemory<byte> messageImprintDigest,
        PdfSignatureHashAlgorithm hashAlgorithm,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Opt-in online revocation fetching (OCSP via AIA, CRL via CDP, issuer
/// certificates via AIA caIssuers) for PAdES-LT. Nothing is fetched unless
/// <see cref="PdfSignatureOptions.FetchRevocationOnline"/> is true.
/// </summary>
public sealed record PdfRevocationFetchOptions
{
    /// <summary>Per-request HTTP timeout. Default: 10 seconds.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Maximum accepted response size per fetch. Default: 2 MiB.</summary>
    public int MaxResponseBytes { get; init; } = 2 * 1024 * 1024;

    /// <summary>Maximum number of HTTP fetches per signing operation. Default: 16.</summary>
    public int MaxFetches { get; init; } = 16;

    /// <summary>Fetch OCSP responses from AIA responders. Default: true.</summary>
    public bool FetchOcsp { get; init; } = true;

    /// <summary>Fetch CRLs from CDP distribution points. Default: true.</summary>
    public bool FetchCrl { get; init; } = true;

    /// <summary>Fetch missing issuer certificates from AIA caIssuers. Default: true.</summary>
    public bool FetchIssuerCertificates { get; init; } = true;

    /// <summary>
    /// When true, a failed fetch aborts signing; when false (default) signing
    /// proceeds with whatever validation data could be collected.
    /// </summary>
    public bool FailOnError { get; init; }

    /// <summary>Optional caller-supplied <see cref="HttpClient"/> (e.g. with a custom handler/proxy).</summary>
    public HttpClient? HttpClient { get; init; }
}

/// <summary>Options for appending a document timestamp (PAdES-LTA <c>/DocTimeStamp</c>, ETSI.RFC3161).</summary>
public sealed record PdfDocTimeStampOptions
{
    /// <summary>Signature field name. Default: <c>"DocTimeStamp1"</c>.</summary>
    public string FieldName { get; init; } = "DocTimeStamp1";

    /// <summary>RFC 3161 TSA configuration (URL or custom provider). Required.</summary>
    public PdfTimestampOptions Timestamp { get; init; } = null!;

    /// <summary>Message-imprint digest algorithm. Default: SHA-256.</summary>
    public PdfSignatureHashAlgorithm HashAlgorithm { get; init; } = PdfSignatureHashAlgorithm.Sha256;

    /// <summary>Optional visible stamp appearance; null emits an invisible widget.</summary>
    public PdfSignatureAppearance? Appearance { get; init; }

    /// <summary>Reserved <c>/Contents</c> placeholder size in bytes. Default: 16384.</summary>
    public int? ContentsPlaceholderBytes { get; init; }
}

/// <summary>
/// A prepared (deferred) external signature: the PDF already carries the
/// signature dictionary with a reserved <c>/Contents</c> placeholder and a
/// patched <c>/ByteRange</c>; only the raw signature value is missing.
/// Send <see cref="DigestToSign"/> (or <see cref="DataToSign"/>) to the
/// HSM/cloud CA, then complete with
/// <c>PdfSigner.CompleteExternalSignatureAsync</c>. The prepared state is
/// self-contained (placeholder PDF + chain + signing time), so it can be
/// persisted between the two phases.
/// </summary>
public sealed record PdfPreparedSignature
{
    /// <summary>PDF bytes with the signature placeholder already appended (incremental update).</summary>
    public byte[] PdfWithPlaceholder { get; init; } = Array.Empty<byte>();

    /// <summary>Signature field name.</summary>
    public string FieldName { get; init; } = string.Empty;

    /// <summary>Digest of the PDF byte ranges (the CMS <c>messageDigest</c> attribute value).</summary>
    public byte[] DocumentDigest { get; init; } = Array.Empty<byte>();

    /// <summary>DER encoding of the CMS <c>SignedAttributes</c> SET — the exact bytes to sign.</summary>
    public byte[] DataToSign { get; init; } = Array.Empty<byte>();

    /// <summary>
    /// Hash of <see cref="DataToSign"/> with <see cref="HashAlgorithm"/>, for
    /// HSM/remote APIs that sign a pre-computed digest.
    /// </summary>
    public byte[] DigestToSign { get; init; } = Array.Empty<byte>();

    /// <summary>Digest algorithm for this signature.</summary>
    public PdfSignatureHashAlgorithm HashAlgorithm { get; init; } = PdfSignatureHashAlgorithm.Sha256;

    /// <summary>RSA padding expected from the external signer (RSA keys only).</summary>
    public PdfRsaSignaturePadding RsaPadding { get; init; } = PdfRsaSignaturePadding.Pkcs1;

    /// <summary>DER certificate chain, signing certificate first.</summary>
    public IReadOnlyList<byte[]> CertificateChainDer { get; init; } = Array.Empty<byte[]>();

    /// <summary>Signing time embedded in the CMS signed attributes.</summary>
    public DateTimeOffset SigningTimeUtc { get; init; }

    /// <summary>Whether the signature uses <c>ETSI.CAdES.detached</c> (true) or <c>adbe.pkcs7.detached</c>.</summary>
    public bool UseCadesDetached { get; init; } = true;
}

/// <summary>Trust outcome of X.509 chain building for a signature (offline, revocation not checked).</summary>
public enum PdfSignatureChainStatus
{
    /// <summary>Chain builds to a trusted root.</summary>
    Trusted = 0,
    /// <summary>Chain is structurally complete but the root is not trusted by this machine.</summary>
    UntrustedRoot = 1,
    /// <summary>Chain could not be completed from the embedded certificates.</summary>
    Incomplete = 2,
    /// <summary>A certificate in the chain is expired / not yet valid at signing time.</summary>
    TimeInvalid = 3,
    /// <summary>Chain building failed for another reason (see errors).</summary>
    Invalid = 4,
    /// <summary>No certificate was embedded (e.g. document timestamp without signer cert parsing).</summary>
    NotChecked = 5
}

/// <summary>Verification details for one signature (or document timestamp) in a PDF.</summary>
public sealed record PdfSignatureInfo
{
    /// <summary>Signature field name (<c>/T</c>), when present.</summary>
    public string? FieldName { get; init; }

    /// <summary>Signer certificate subject (or TSA subject for document timestamps).</summary>
    public string? SignerSubject { get; init; }

    /// <summary>Signer certificate issuer.</summary>
    public string? Issuer { get; init; }

    /// <summary>Signer certificate serial number (hex).</summary>
    public string? SerialNumber { get; init; }

    /// <summary><c>/SubFilter</c> value, e.g. <c>ETSI.CAdES.detached</c>.</summary>
    public string? SubFilter { get; init; }

    /// <summary>True for a <c>/DocTimeStamp</c> (PAdES-LTA) instead of a signer signature.</summary>
    public bool IsDocTimeStamp { get; init; }

    /// <summary>DocMDP certification level, when this is a certification signature.</summary>
    public PdfCertificationLevel CertificationLevel { get; init; } = PdfCertificationLevel.None;

    /// <summary>CMS <c>signingTime</c> attribute (UTC), when present.</summary>
    public DateTimeOffset? SigningTimeUtc { get; init; }

    /// <summary>Signature timestamp (PAdES-T) / document timestamp generation time (UTC), when present.</summary>
    public DateTimeOffset? TimestampTimeUtc { get; init; }

    /// <summary>True when the timestamp token's message imprint matches the signed data.</summary>
    public bool TimestampImprintValid { get; init; }

    /// <summary>The four <c>/ByteRange</c> integers.</summary>
    public IReadOnlyList<long> ByteRange { get; init; } = Array.Empty<long>();

    /// <summary>File length covered by this signature's revision (end of the second byte range).</summary>
    public long RevisionLength { get; init; }

    /// <summary>True when the byte range covers the whole current file (no later incremental updates).</summary>
    public bool CoversWholeDocument { get; init; }

    /// <summary>True when the CMS <c>messageDigest</c> matches the recomputed byte-range digest.</summary>
    public bool DocumentDigestValid { get; init; }

    /// <summary>True when the CMS signature value verifies against the signer certificate.</summary>
    public bool SignatureValid { get; init; }

    /// <summary>Overall cryptographic integrity: digest + signature (and timestamp imprint when present).</summary>
    public bool IntegrityValid => DocumentDigestValid && SignatureValid;

    /// <summary>Subjects of the embedded certificate chain, signer first.</summary>
    public IReadOnlyList<string> CertificateChainSubjects { get; init; } = Array.Empty<string>();

    /// <summary>Offline chain-building outcome.</summary>
    public PdfSignatureChainStatus ChainStatus { get; init; } = PdfSignatureChainStatus.NotChecked;

    /// <summary>True when the catalog carries a <c>/DSS</c> (PAdES-LT validation data).</summary>
    public bool HasDocumentSecurityStore { get; init; }

    /// <summary>Human-readable problems found while verifying this signature.</summary>
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

/// <summary>Result of verifying every signature in a PDF.</summary>
public sealed record PdfSignatureVerificationResult
{
    /// <summary>All signatures/document timestamps found, in document order.</summary>
    public IReadOnlyList<PdfSignatureInfo> Signatures { get; init; } = Array.Empty<PdfSignatureInfo>();

    /// <summary>True when at least one signature exists and every signature is integrity-valid.</summary>
    public bool AllIntegrityValid =>
        Signatures.Count > 0 && Signatures.All(s => s.IntegrityValid);
}
