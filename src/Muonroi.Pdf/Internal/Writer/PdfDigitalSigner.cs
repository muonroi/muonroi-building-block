using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Pure-BCL PAdES-B/T/LT (<c>ETSI.CAdES.detached</c>) and PKCS#7 (<c>adbe.pkcs7.detached</c>) PDF digital signer.
/// Zero third-party dependencies — encodes RFC 5652 CMS <c>SignedData</c> DER directly using
/// <see cref="AsnWriter"/> and signs with <see cref="RSA"/> (PKCS#1 v1.5 or PSS) or
/// <see cref="ECDsa"/> from .NET 8 BCL. Supports SHA-256/384/512, full PFX chain
/// loading, external (HSM/cloud) signature values and async RFC 3161 timestamping.
/// </summary>
/// <summary>
/// CMS did not fit the reserved /Contents placeholder. Carries the exact CMS
/// length so auto-sizing callers can grow the placeholder and retry once with
/// a placeholder that is known to fit; explicit-placeholder callers surface it
/// as the public SIG-OVERFLOW <see cref="PdfFormatException"/> (PdfFormatException
/// is sealed, so this internal carrier is converted at public boundaries).
/// </summary>
internal sealed class PdfCmsOverflowException(int cmsLength, int placeholderBytes)
    : Exception($"CMS signature ({cmsLength} bytes) exceeds placeholder capacity ({placeholderBytes} bytes).")
{
    internal int CmsLength { get; } = cmsLength;
    internal int PlaceholderBytes { get; } = placeholderBytes;

    internal PdfFormatException ToPublic() => new("SIG-OVERFLOW",
        Message + " Increase PdfSignatureOptions.ContentsPlaceholderBytes.");
}

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal static class PdfDigitalSigner
{
    /// <summary>Legacy fixed placeholder, used only when no chain is known to size from.</summary>
    internal const int ContentsPlaceholderBytes = 16384;

    /// <summary>Small safety margin added to the exact CMS estimate (bytes of DER, doubled as hex in file).</summary>
    internal const int PlaceholderMarginBytes = 64;

    /// <summary>
    /// Allowance for an RFC 3161 timestamp token, whose size (TSA chain) is only
    /// known after signing. Grow-and-retry covers tokens larger than this.
    /// </summary>
    internal const int TimestampTokenAllowanceBytes = 8192;
    internal const string ByteRangePlaceholder = "[0000000000 0000000000 0000000000 0000000000]";
    internal const string OidSignatureTimeStampToken = "1.2.840.113549.1.9.16.2.14";
    internal const string OidRsaPss = "1.2.840.113549.1.1.10";

    private const string OidData = "1.2.840.113549.1.7.1";
    private const string OidSignedData = "1.2.840.113549.1.7.2";
    private const string OidRsaEncryption = "1.2.840.113549.1.1.1";
    private const string OidEcPublicKey = "1.2.840.10045.2.1";
    private const string OidContentType = "1.2.840.113549.1.9.3";
    private const string OidMessageDigest = "1.2.840.113549.1.9.4";
    private const string OidSigningTime = "1.2.840.113549.1.9.5";
    private const string OidSigningCertificateV2 = "1.2.840.113549.1.9.16.2.47";

    internal static int PlaceholderBytes(PdfSignatureOptions options) =>
        ValidatePlaceholder(options.ContentsPlaceholderBytes);

    /// <summary>
    /// Resolves the /Contents placeholder size. An explicit
    /// <see cref="PdfSignatureOptions.ContentsPlaceholderBytes"/> is honored
    /// exactly. Otherwise the CMS is pre-built with a zero digest and a dummy
    /// signature of the exact (RSA) or maximum (ECDSA) length, so the estimate
    /// is exact apart from an optional timestamp token; the placeholder is the
    /// estimate plus <see cref="PlaceholderMarginBytes"/> instead of the legacy
    /// fixed 16 KiB (32 KiB of hex in the file, mostly zero padding).
    /// </summary>
    internal static int PlaceholderBytes(
        PdfSignatureOptions options, IReadOnlyList<byte[]>? chainDer, DateTimeOffset signingTime)
    {
        if (options.ContentsPlaceholderBytes is { } explicitBytes)
            return ValidatePlaceholder(explicitBytes);
        if (chainDer is null || chainDer.Count == 0)
            return ContentsPlaceholderBytes;
        int estimate = EstimateCmsLength(options, chainDer, signingTime);
        return Math.Clamp(estimate + PlaceholderMarginBytes, 1024, 1024 * 1024);
    }

    /// <summary>Exact CMS length for these options/chain, plus a timestamp-token allowance when configured.</summary>
    internal static int EstimateCmsLength(
        PdfSignatureOptions options, IReadOnlyList<byte[]> chainDer, DateTimeOffset signingTime)
    {
        using X509Certificate2 cert = LoadCertificateDer(chainDer[0]);
        byte[] zeroDigest = new byte[PdfTsaClient.HashLength(options.HashAlgorithm)];
        byte[] signedAttrs = EncodeSignedAttributes(
            cert, zeroDigest, options.UseCadesDetached, signingTime, options.HashAlgorithm);
        byte[] dummySignature = new byte[SignatureLengthEstimate(cert)];
        byte[] cms = AssembleCms(cert, chainDer.ToList(), signedAttrs, dummySignature,
            SignatureAlgorithmOid(cert, options.HashAlgorithm, options.RsaPadding),
            options.HashAlgorithm, options.RsaPadding, timeStampTokenDer: null);
        // A timestamp token is wrapped in an unsigned-attribute SET
        // ([1] { SEQUENCE { OID, SET OF token } }): allowance + ~32 B wrapper.
        return options.Timestamp is null
            ? cms.Length
            : cms.Length + TimestampTokenAllowanceBytes + 32;
    }

    /// <summary>RSA signature length is the modulus size; ECDSA DER length is bounded by the field size.</summary>
    internal static int SignatureLengthEstimate(X509Certificate2 cert)
    {
        using RSA? rsa = cert.GetRSAPublicKey();
        if (rsa is not null)
            return (rsa.KeySize + 7) / 8;
        using ECDsa? ecdsa = cert.GetECDsaPublicKey();
        if (ecdsa is not null)
        {
            int fieldBytes = (ecdsa.KeySize + 7) / 8;
            // SEQUENCE { INTEGER r, INTEGER s } with sign padding on both integers.
            return 2 + 2 * (2 + fieldBytes + 1) + 2;
        }
        throw new PdfFormatException("SIG-ALG",
            $"Unsupported signing key algorithm OID {cert.PublicKey.Oid.Value}; only RSA and ECDSA are supported.");
    }

    internal static int ValidatePlaceholder(int? requested)
    {
        int value = requested ?? ContentsPlaceholderBytes;
        if (value < 1024 || value > 1024 * 1024)
            throw new PdfFormatException("SIG-PLACEHOLDER-SIZE",
                $"ContentsPlaceholderBytes must be between 1024 and 1048576, got {value}.");
        return value;
    }

    internal static byte[] SignInPlace(byte[] pdfBytes, PdfSignatureOptions options)
        => SignInPlaceWithCms(pdfBytes, options).SignedPdf;

    /// <summary>Synchronous in-place signing (PFX key; TSA only via custom offline provider).</summary>
    internal static (byte[] SignedPdf, byte[] SignatureCmsDer) SignInPlaceWithCms(
        byte[] pdfBytes, PdfSignatureOptions options)
    {
        (X509Certificate2 cert, List<X509Certificate2> chain) = LoadPfxChain(options);
        using (cert)
        {
            try
            {
                int placeholder = PlaceholderBytes(options);
                (int openAngle, int closeAngle) = LocatePlaceholder(pdfBytes, placeholder);
                PatchByteRange(pdfBytes, openAngle, closeAngle);
                byte[] docDigest = ComputeByteRangeDigest(pdfBytes, openAngle, closeAngle, options.HashAlgorithm);
                byte[] cmsDer = BuildCmsSignedData(
                    cert, docDigest, options.UseCadesDetached,
                    options.SigningTimeUtc ?? DateTimeOffset.UtcNow,
                    MergeChainDer(chain.Select(c => c.RawData),
                        options.AdditionalChainCertificatesDer,
                        options.LtvValidationData?.ExtraCertificates),
                    options.Timestamp, options.HashAlgorithm, options.RsaPadding);
                EmbedCms(pdfBytes, openAngle, placeholder, cmsDer);
                return (pdfBytes, cmsDer);
            }
            finally
            {
                foreach (X509Certificate2 c in chain) c.Dispose();
            }
        }
    }

    /// <summary>Async in-place signing: PFX or external signer, async TSA.</summary>
    internal static async Task<(byte[] SignedPdf, byte[] SignatureCmsDer)> SignInPlaceWithCmsAsync(
        byte[] pdfBytes,
        PdfSignatureOptions options,
        IReadOnlyList<byte[]>? resolvedChainDer = null,
        CancellationToken cancellationToken = default)
    {
        int placeholder = PlaceholderBytes(options);
        (int openAngle, int closeAngle) = LocatePlaceholder(pdfBytes, placeholder);
        PatchByteRange(pdfBytes, openAngle, closeAngle);
        byte[] docDigest = ComputeByteRangeDigest(pdfBytes, openAngle, closeAngle, options.HashAlgorithm);
        DateTimeOffset signingTime = options.SigningTimeUtc ?? DateTimeOffset.UtcNow;

        byte[] cmsDer;
        if (options.ExternalSignature is { } external)
        {
            List<byte[]> chainDer = resolvedChainDer?.ToList() ?? external.CertificateChainDer.ToList();
            if (chainDer.Count == 0)
                throw new PdfFormatException("SIG-NO-CERT", "IExternalSignature.CertificateChainDer is empty.");
            using X509Certificate2 cert = LoadCertificateDer(chainDer[0]);
            byte[] signedAttrs = EncodeSignedAttributes(
                cert, docDigest, options.UseCadesDetached, signingTime, options.HashAlgorithm);
            byte[] signature = await external.SignAsync(
                signedAttrs, options.HashAlgorithm, options.RsaPadding, cancellationToken).ConfigureAwait(false);
            if (signature is null || signature.Length == 0)
                throw new PdfFormatException("SIG-EXTERNAL-EMPTY", "External signer returned an empty signature value.");
            byte[]? tsToken = await RequestTimestampAsync(options, signature, cancellationToken).ConfigureAwait(false);
            cmsDer = AssembleCms(cert, chainDer, signedAttrs, signature,
                SignatureAlgorithmOid(cert, options.HashAlgorithm, options.RsaPadding),
                options.HashAlgorithm, options.RsaPadding, tsToken);
        }
        else
        {
            (X509Certificate2 cert, List<X509Certificate2> chain) = LoadPfxChain(options);
            using (cert)
            {
                try
                {
                    List<byte[]> chainDer = resolvedChainDer?.ToList()
                        ?? MergeChainDer(chain.Select(c => c.RawData),
                            options.AdditionalChainCertificatesDer,
                            options.LtvValidationData?.ExtraCertificates);
                    byte[] signedAttrs = EncodeSignedAttributes(
                        cert, docDigest, options.UseCadesDetached, signingTime, options.HashAlgorithm);
                    byte[] signature = SignSignedAttributes(cert, signedAttrs, options.HashAlgorithm, options.RsaPadding);
                    byte[]? tsToken = await RequestTimestampAsync(options, signature, cancellationToken).ConfigureAwait(false);
                    cmsDer = AssembleCms(cert, chainDer, signedAttrs, signature,
                        SignatureAlgorithmOid(cert, options.HashAlgorithm, options.RsaPadding),
                        options.HashAlgorithm, options.RsaPadding, tsToken);
                }
                finally
                {
                    foreach (X509Certificate2 c in chain) c.Dispose();
                }
            }
        }
        EmbedCms(pdfBytes, openAngle, placeholder, cmsDer);
        return (pdfBytes, cmsDer);
    }

    private static async Task<byte[]?> RequestTimestampAsync(
        PdfSignatureOptions options, byte[] signature, CancellationToken ct) =>
        options.Timestamp is null
            ? null
            : await PdfTsaClient.RequestTimeStampTokenAsync(
                options.Timestamp, signature, options.HashAlgorithm, ct).ConfigureAwait(false);

    /// <summary>Finds the last signature placeholder; returns indexes of the Contents '&lt;' and '&gt;'.</summary>
    internal static (int OpenAngle, int CloseAngle) LocatePlaceholder(byte[] pdfBytes, int placeholderBytes)
    {
        byte[] brNeedle = Encoding.ASCII.GetBytes(ByteRangePlaceholder);
        int brPos = pdfBytes.AsSpan().LastIndexOf(brNeedle);
        if (brPos < 0)
            throw new PdfFormatException("SIG-PLACEHOLDER", "Signature /ByteRange placeholder not found.");
        byte[] contentsPrefix = "/Contents <"u8.ToArray();
        int rel = pdfBytes.AsSpan(brPos).IndexOf(contentsPrefix);
        if (rel < 0)
            throw new PdfFormatException("SIG-PLACEHOLDER", "Signature /Contents placeholder not found.");
        int openAngle = brPos + rel + contentsPrefix.Length - 1;
        int closeAngle = openAngle + 1 + placeholderBytes * 2;
        if (closeAngle >= pdfBytes.Length || pdfBytes[closeAngle] != (byte)'>')
            throw new PdfFormatException("SIG-PLACEHOLDER", "Signature /Contents closing delimiter mismatch.");
        return (openAngle, closeAngle);
    }

    internal static void PatchByteRange(byte[] pdfBytes, int openAngle, int closeAngle)
    {
        byte[] brNeedle = Encoding.ASCII.GetBytes(ByteRangePlaceholder);
        int brPos = pdfBytes.AsSpan().LastIndexOf(brNeedle);
        if (brPos < 0 || brPos > openAngle)
            throw new PdfFormatException("SIG-PLACEHOLDER", "Signature /ByteRange placeholder not found.");
        int range2Offset = closeAngle + 1;
        string actual = $"[0 {openAngle} {range2Offset} {pdfBytes.Length - range2Offset}]";
        if (actual.Length > ByteRangePlaceholder.Length)
            throw new PdfFormatException("SIG-BYTERANGE", "Formatted /ByteRange exceeds placeholder width.");
        Encoding.ASCII.GetBytes(actual.PadRight(ByteRangePlaceholder.Length, ' '))
            .CopyTo(pdfBytes.AsSpan(brPos));
    }

    internal static byte[] ComputeByteRangeDigest(
        byte[] pdfBytes, int openAngle, int closeAngle, PdfSignatureHashAlgorithm hashAlgorithm)
    {
        using var hasher = IncrementalHash.CreateHash(PdfTsaClient.HashName(hashAlgorithm));
        hasher.AppendData(pdfBytes, 0, openAngle);
        hasher.AppendData(pdfBytes, closeAngle + 1, pdfBytes.Length - closeAngle - 1);
        return hasher.GetHashAndReset();
    }

    internal static void EmbedCms(byte[] pdfBytes, int openAngle, int placeholderBytes, byte[] cmsDer)
    {
        if (cmsDer.Length > placeholderBytes)
            throw new PdfCmsOverflowException(cmsDer.Length, placeholderBytes);
        string hex = Convert.ToHexString(cmsDer).PadRight(placeholderBytes * 2, '0');
        Encoding.ASCII.GetBytes(hex).CopyTo(pdfBytes.AsSpan(openAngle + 1));
    }

    internal static List<byte[]> MergeChainDer(params IEnumerable<byte[]>?[] sources)
    {
        var result = new List<byte[]>();
        foreach (IEnumerable<byte[]>? source in sources)
        {
            if (source is null) continue;
            foreach (byte[] der in source)
            {
                if (der is null || der.Length == 0) continue;
                if (!result.Any(existing => existing.AsSpan().SequenceEqual(der)))
                    result.Add(der);
            }
        }
        return result;
    }

    internal static string ExtractSignerCommonName(PdfSignatureOptions options)
    {
        IReadOnlyList<byte[]>? externalChain =
            options.ExternalSignature?.CertificateChainDer ?? options.ExternalCertificateChainDer;
        if (externalChain is { Count: > 0 })
        {
            using X509Certificate2 extCert = LoadCertificateDer(externalChain[0]);
            return ExtractSignerCommonName(extCert);
        }
        (X509Certificate2 cert, List<X509Certificate2> chain) = LoadPfxChain(options);
        using (cert)
        {
            try { return ExtractSignerCommonName(cert); }
            finally { foreach (X509Certificate2 c in chain) c.Dispose(); }
        }
    }

    internal static string ExtractSignerCommonName(X509Certificate2 cert)
    {
        string simple = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        if (!string.IsNullOrWhiteSpace(simple))
            return simple.Trim();
        string subject = cert.Subject ?? string.Empty;
        foreach (string part in subject.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
            {
                string value = part[3..].Trim().Trim('"');
                if (!string.IsNullOrEmpty(value))
                    return value;
            }
        }
        return subject.Trim();
    }

    internal static X509Certificate2 LoadCertificateDer(byte[] der)
    {
        try { return new X509Certificate2(der); }
        catch (Exception ex)
        {
            throw new PdfFormatException("SIG-CERT-INVALID",
                $"Failed to load X.509 certificate DER: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Loads the full PFX: signing certificate (private key; digitalSignature usage
    /// preferred, CA certs deprioritised) plus every other certificate in the
    /// container, ordered signer-first by issuer linkage. Caller disposes all.
    /// </summary>
    internal static (X509Certificate2 Signing, List<X509Certificate2> Chain) LoadPfxChain(
        PdfSignatureOptions options)
    {
        if (options.CertificatePfxBytes is null || options.CertificatePfxBytes.Length == 0)
            throw new PdfFormatException("SIG-NO-CERT",
                "PdfSignatureOptions.CertificatePfxBytes is empty and no external signer is configured.");
        var collection = new X509Certificate2Collection();
        try
        {
            collection.Import(options.CertificatePfxBytes, options.CertificatePassword,
                X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (Exception ex)
        {
            throw new PdfFormatException("SIG-CERT-INVALID",
                $"Failed to load signing certificate PFX: {ex.Message}", ex);
        }
        var all = collection.Cast<X509Certificate2>().ToList();
        X509Certificate2? signing = all
            .Where(c => c.HasPrivateKey)
            .OrderByDescending(HasDigitalSignatureUsage)
            .ThenBy(c => IsCa(c) ? 1 : 0)
            .FirstOrDefault();
        if (signing is null)
        {
            foreach (X509Certificate2 c in all) c.Dispose();
            throw new PdfFormatException("SIG-NO-KEY",
                "PFX does not contain a certificate with a private key.");
        }
        var ordered = new List<X509Certificate2> { signing };
        var remaining = all.Where(c => !ReferenceEquals(c, signing)).ToList();
        X509Certificate2 current = signing;
        while (true)
        {
            X509Certificate2? issuer = remaining.FirstOrDefault(c =>
                c.SubjectName.RawData.AsSpan().SequenceEqual(current.IssuerName.RawData)
                && !c.SubjectName.RawData.AsSpan().SequenceEqual(current.SubjectName.RawData));
            if (issuer is null) break;
            ordered.Add(issuer);
            remaining.Remove(issuer);
            current = issuer;
        }
        ordered.AddRange(remaining);
        return (signing, ordered);
    }

    private static bool HasDigitalSignatureUsage(X509Certificate2 cert) =>
        cert.Extensions.OfType<X509KeyUsageExtension>()
            .Any(e => e.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature));

    private static bool IsCa(X509Certificate2 cert) =>
        cert.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority);

    internal static byte[] BuildCmsSignedData(
        X509Certificate2 cert,
        byte[] contentSha256,
        bool includeCadesSigningCertV2,
        DateTimeOffset signingTimeUtc,
        IReadOnlyList<byte[]>? extraCertificates = null,
        PdfTimestampOptions? timestampOptions = null)
        => BuildCmsSignedData(cert, contentSha256, includeCadesSigningCertV2, signingTimeUtc,
            extraCertificates, timestampOptions,
            PdfSignatureHashAlgorithm.Sha256, PdfRsaSignaturePadding.Pkcs1);

    internal static byte[] BuildCmsSignedData(
        X509Certificate2 cert,
        byte[] contentDigest,
        bool includeCadesSigningCertV2,
        DateTimeOffset signingTimeUtc,
        IReadOnlyList<byte[]>? chainCertificatesDer,
        PdfTimestampOptions? timestampOptions,
        PdfSignatureHashAlgorithm hashAlgorithm,
        PdfRsaSignaturePadding rsaPadding)
    {
        byte[] signedAttrs = EncodeSignedAttributes(
            cert, contentDigest, includeCadesSigningCertV2, signingTimeUtc, hashAlgorithm);
        byte[] signature = SignSignedAttributes(cert, signedAttrs, hashAlgorithm, rsaPadding);
        byte[]? tsToken = timestampOptions is not null
            ? PdfTsaClient.RequestTimeStampToken(timestampOptions, signature, hashAlgorithm)
            : null;
        List<byte[]> chain = MergeChainDer(new[] { cert.RawData }, chainCertificatesDer);
        return AssembleCms(cert, chain, signedAttrs, signature,
            SignatureAlgorithmOid(cert, hashAlgorithm, rsaPadding),
            hashAlgorithm, rsaPadding, tsToken);
    }

    internal static byte[] SignSignedAttributes(
        X509Certificate2 cert, byte[] signedAttrsDer,
        PdfSignatureHashAlgorithm hashAlgorithm, PdfRsaSignaturePadding rsaPadding)
    {
        HashAlgorithmName hash = PdfTsaClient.HashName(hashAlgorithm);
        using RSA? rsa = cert.GetRSAPrivateKey();
        if (rsa is not null)
        {
            return rsa.SignData(signedAttrsDer, hash,
                rsaPadding == PdfRsaSignaturePadding.Pss
                    ? RSASignaturePadding.Pss
                    : RSASignaturePadding.Pkcs1);
        }
        using ECDsa? ecdsa = cert.GetECDsaPrivateKey();
        if (ecdsa is null)
            throw new PdfFormatException("SIG-ALG", "Only RSA and ECDSA signing keys are supported.");
        return ecdsa.SignData(signedAttrsDer, hash, DSASignatureFormat.Rfc3279DerSequence);
    }

    internal static bool IsRsaCertificate(X509Certificate2 cert) =>
        cert.PublicKey.Oid.Value == OidRsaEncryption || cert.PublicKey.Oid.Value == OidRsaPss;

    internal static string SignatureAlgorithmOid(
        X509Certificate2 cert, PdfSignatureHashAlgorithm hashAlgorithm, PdfRsaSignaturePadding rsaPadding)
    {
        if (IsRsaCertificate(cert))
        {
            if (rsaPadding == PdfRsaSignaturePadding.Pss)
                return OidRsaPss;
            return hashAlgorithm switch
            {
                PdfSignatureHashAlgorithm.Sha384 => "1.2.840.113549.1.1.12",
                PdfSignatureHashAlgorithm.Sha512 => "1.2.840.113549.1.1.13",
                _ => "1.2.840.113549.1.1.11"
            };
        }
        if (cert.PublicKey.Oid.Value == OidEcPublicKey)
        {
            return hashAlgorithm switch
            {
                PdfSignatureHashAlgorithm.Sha384 => "1.2.840.10045.4.3.3",
                PdfSignatureHashAlgorithm.Sha512 => "1.2.840.10045.4.3.4",
                _ => "1.2.840.10045.4.3.2"
            };
        }
        throw new PdfFormatException("SIG-ALG",
            $"Unsupported signing key algorithm OID {cert.PublicKey.Oid.Value}; only RSA and ECDSA are supported.");
    }

    /// <summary>Assembles CMS SignedData from signed attributes + raw signature value (local or external).</summary>
    internal static byte[] AssembleCms(
        X509Certificate2 signerCert,
        IReadOnlyList<byte[]> chainCertificatesDer,
        byte[] signedAttrsSetDer,
        byte[] signatureBytes,
        string signatureAlgorithmOid,
        PdfSignatureHashAlgorithm hashAlgorithm,
        PdfRsaSignaturePadding rsaPadding,
        byte[]? timeStampTokenDer = null)
    {
        byte[] signedAttrsImplicit0 = (byte[])signedAttrsSetDer.Clone();
        signedAttrsImplicit0[0] = 0xA0;
        List<byte[]> embedded = MergeChainDer(new[] { signerCert.RawData }, chainCertificatesDer);

        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            w.WriteObjectIdentifier(OidSignedData);
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            {
                using (w.PushSequence())
                {
                    w.WriteInteger(1);
                    using (w.PushSetOf())
                        WriteAlgorithmIdentifier(w, PdfTsaClient.HashOid(hashAlgorithm), writeNullParam: true);
                    using (w.PushSequence())
                        w.WriteObjectIdentifier(OidData);
                    using (w.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                    {
                        foreach (byte[] der in embedded)
                            w.WriteEncodedValue(der);
                    }
                    using (w.PushSetOf())
                    {
                        using (w.PushSequence())
                        {
                            w.WriteInteger(1);
                            using (w.PushSequence())
                            {
                                w.WriteEncodedValue(signerCert.IssuerName.RawData);
                                byte[] serialBe = signerCert.GetSerialNumber();
                                Array.Reverse(serialBe);
                                w.WriteInteger(new System.Numerics.BigInteger(
                                    serialBe, isUnsigned: true, isBigEndian: true));
                            }
                            WriteAlgorithmIdentifier(w, PdfTsaClient.HashOid(hashAlgorithm), writeNullParam: true);
                            w.WriteEncodedValue(signedAttrsImplicit0);
                            WriteSignatureAlgorithmIdentifier(w, signatureAlgorithmOid, hashAlgorithm);
                            w.WriteOctetString(signatureBytes);
                            if (timeStampTokenDer is not null)
                            {
                                using (w.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
                                {
                                    using (w.PushSequence())
                                    {
                                        w.WriteObjectIdentifier(OidSignatureTimeStampToken);
                                        using (w.PushSetOf())
                                            w.WriteEncodedValue(timeStampTokenDer);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        return w.Encode();
    }

    private static void WriteSignatureAlgorithmIdentifier(
        AsnWriter w, string oid, PdfSignatureHashAlgorithm hashAlgorithm)
    {
        using (w.PushSequence())
        {
            w.WriteObjectIdentifier(oid);
            if (oid == OidRsaPss)
            {
                // RSASSA-PSS-params (RFC 4055). .NET Pss = MGF1(same hash), salt = hash length.
                using (w.PushSequence())
                {
                    using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                        WriteAlgorithmIdentifier(w, PdfTsaClient.HashOid(hashAlgorithm), writeNullParam: true);
                    using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
                    {
                        using (w.PushSequence())
                        {
                            w.WriteObjectIdentifier("1.2.840.113549.1.1.8"); // id-mgf1
                            WriteAlgorithmIdentifier(w, PdfTsaClient.HashOid(hashAlgorithm), writeNullParam: true);
                        }
                    }
                    using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 2, isConstructed: true)))
                        w.WriteInteger(PdfTsaClient.HashLength(hashAlgorithm));
                }
            }
            else if (oid.StartsWith("1.2.840.113549.1.1.", StringComparison.Ordinal))
            {
                w.WriteNull();
            }
        }
    }

    internal static byte[] EncodeSignedAttributes(
        X509Certificate2 cert,
        byte[] contentDigest,
        bool includeCadesSigningCertV2,
        DateTimeOffset signingTimeUtc,
        PdfSignatureHashAlgorithm hashAlgorithm = PdfSignatureHashAlgorithm.Sha256)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSetOf())
        {
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier(OidContentType);
                using (w.PushSetOf())
                    w.WriteObjectIdentifier(OidData);
            }
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier(OidSigningTime);
                using (w.PushSetOf())
                    w.WriteUtcTime(signingTimeUtc);
            }
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier(OidMessageDigest);
                using (w.PushSetOf())
                    w.WriteOctetString(contentDigest);
            }
            if (includeCadesSigningCertV2)
            {
                byte[] certHash = PdfTsaClient.HashData(hashAlgorithm, cert.RawData);
                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier(OidSigningCertificateV2);
                    using (w.PushSetOf())
                    {
                        using (w.PushSequence())
                        {
                            using (w.PushSequence())
                            {
                                using (w.PushSequence())
                                {
                                    if (hashAlgorithm != PdfSignatureHashAlgorithm.Sha256)
                                        WriteAlgorithmIdentifier(
                                            w, PdfTsaClient.HashOid(hashAlgorithm), writeNullParam: true);
                                    w.WriteOctetString(certHash);
                                }
                            }
                        }
                    }
                }
            }
        }
        return w.Encode();
    }

    private static void WriteAlgorithmIdentifier(AsnWriter w, string oid, bool writeNullParam)
    {
        using (w.PushSequence())
        {
            w.WriteObjectIdentifier(oid);
            if (writeNullParam)
                w.WriteNull();
        }
    }
}
