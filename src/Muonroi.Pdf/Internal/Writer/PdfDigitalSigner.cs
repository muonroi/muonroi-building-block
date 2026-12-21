using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Pure-BCL PAdES-B/T/LT (<c>ETSI.CAdES.detached</c>) and PKCS#7 (<c>adbe.pkcs7.detached</c>) PDF digital signer.
/// Zero third-party dependencies — encodes RFC 5652 CMS <c>SignedData</c> DER directly using
/// <see cref="AsnWriter"/> and signs with <see cref="RSA"/> or <see cref="ECDsa"/> from .NET 8 BCL.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal static class PdfDigitalSigner
{
    internal const int ContentsPlaceholderBytes = 16384; // 32768 hex chars (fits PAdES-T timestamp + cert chain)
    internal const string ByteRangePlaceholder = "[0000000000 0000000000 0000000000 0000000000]";
    internal const string OidSignatureTimeStampToken = "1.2.840.113549.1.9.16.2.14";

    // Standard OIDs (RFC 5652 / RFC 5126 / ETSI EN 319 142-1)
    private const string OidData = "1.2.840.113549.1.7.1";
    private const string OidSignedData = "1.2.840.113549.1.7.2";
    private const string OidSha256 = "2.16.840.1.101.3.4.2.1";
    private const string OidRsaEncryption = "1.2.840.113549.1.1.1";
    private const string OidSha256WithRsa = "1.2.840.113549.1.1.11";
    private const string OidEcdsaWithSha256 = "1.2.840.10045.4.3.2";
    private const string OidContentType = "1.2.840.113549.1.9.3";
    private const string OidMessageDigest = "1.2.840.113549.1.9.4";
    private const string OidSigningTime = "1.2.840.113549.1.9.5";
    private const string OidSigningCertificateV2 = "1.2.840.113549.1.9.16.2.47";

    /// <summary>
    /// Patches <c>/ByteRange</c> and <c>/Contents</c> in-place inside <paramref name="pdfBytes"/>
    /// with a real cryptographic CMS/CAdES detached signature over the two byte ranges.
    /// </summary>
    internal static byte[] SignInPlace(byte[] pdfBytes, PdfSignatureOptions options)
        => SignInPlaceWithCms(pdfBytes, options).SignedPdf;

    /// <summary>
    /// Patches <c>/ByteRange</c> and <c>/Contents</c> in-place inside <paramref name="pdfBytes"/>
    /// and returns both the signed PDF bytes and the raw DER-encoded CMS <c>SignedData</c>
    /// (needed for PAdES-LT <c>/DSS /VRI</c> SHA-1 keying).
    /// </summary>
    internal static (byte[] SignedPdf, byte[] SignatureCmsDer) SignInPlaceWithCms(
        byte[] pdfBytes,
        PdfSignatureOptions options)
    {
        if (options.CertificatePfxBytes is null || options.CertificatePfxBytes.Length == 0)
            throw new PdfFormatException("SIG-NO-CERT", "PdfSignatureOptions.CertificatePfxBytes is empty.");

        using X509Certificate2 cert = LoadSigningCertificate(options);

        if (!cert.HasPrivateKey)
            throw new PdfFormatException("SIG-NO-KEY", "Signing certificate does not contain a private key.");

        byte[] brNeedle = Encoding.ASCII.GetBytes(ByteRangePlaceholder);
        int brPos = pdfBytes.AsSpan().IndexOf(brNeedle);
        if (brPos < 0)
            throw new PdfFormatException("SIG-PLACEHOLDER", "Signature /ByteRange placeholder not found.");

        byte[] contentsPrefix = "/Contents <"u8.ToArray();
        int contentsKeyPos = pdfBytes.AsSpan(brPos).IndexOf(contentsPrefix);
        if (contentsKeyPos < 0)
            throw new PdfFormatException("SIG-PLACEHOLDER", "Signature /Contents placeholder not found.");

        int openAnglePos = brPos + contentsKeyPos + contentsPrefix.Length - 1; // index of '<'
        int closeAnglePos = openAnglePos + 1 + ContentsPlaceholderBytes * 2;   // index of '>'
        if (closeAnglePos >= pdfBytes.Length || pdfBytes[closeAnglePos] != (byte)'>')
            throw new PdfFormatException("SIG-PLACEHOLDER", "Signature /Contents closing delimiter mismatch.");

        int range1Offset = 0;
        int range1Len = openAnglePos;
        int range2Offset = closeAnglePos + 1;
        int range2Len = pdfBytes.Length - range2Offset;

        string actualByteRange = $"[{range1Offset} {range1Len} {range2Offset} {range2Len}]";
        if (actualByteRange.Length > ByteRangePlaceholder.Length)
            throw new PdfFormatException("SIG-BYTERANGE", "Formatted /ByteRange exceeds placeholder width.");

        string paddedByteRange = actualByteRange.PadRight(ByteRangePlaceholder.Length, ' ');
        Encoding.ASCII.GetBytes(paddedByteRange).CopyTo(pdfBytes.AsSpan(brPos));

        // Compute SHA-256 digest over [0 .. openAnglePos) || [closeAnglePos + 1 .. end)
        byte[] pdfHash;
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            hasher.AppendData(pdfBytes, range1Offset, range1Len);
            hasher.AppendData(pdfBytes, range2Offset, range2Len);
            pdfHash = hasher.GetHashAndReset();
        }

        byte[] cmsDer = BuildCmsSignedData(
            cert,
            pdfHash,
            options.UseCadesDetached,
            DateTimeOffset.UtcNow,
            options.LtvValidationData?.ExtraCertificates,
            options.Timestamp);
        if (cmsDer.Length > ContentsPlaceholderBytes)
            throw new PdfFormatException("SIG-OVERFLOW",
                $"CMS signature ({cmsDer.Length} bytes) exceeds placeholder capacity ({ContentsPlaceholderBytes} bytes).");

        string hexSig = Convert.ToHexString(cmsDer).PadRight(ContentsPlaceholderBytes * 2, '0');
        Encoding.ASCII.GetBytes(hexSig).CopyTo(pdfBytes.AsSpan(openAnglePos + 1));

        return (pdfBytes, cmsDer);
    }

    /// <summary>
    /// Extracts the signer subject Common Name (CN) from <see cref="PdfSignatureOptions.CertificatePfxBytes"/>
    /// for visible signature appearance stamps.
    /// </summary>
    internal static string ExtractSignerCommonName(PdfSignatureOptions options)
    {
        if (options.CertificatePfxBytes is null || options.CertificatePfxBytes.Length == 0)
            throw new PdfFormatException("SIG-NO-CERT", "PdfSignatureOptions.CertificatePfxBytes is empty.");

        using X509Certificate2 cert = LoadSigningCertificate(options);
        return ExtractSignerCommonName(cert);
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

    internal static byte[] BuildCmsSignedData(
        X509Certificate2 cert,
        byte[] contentSha256,
        bool includeCadesSigningCertV2,
        DateTimeOffset signingTimeUtc,
        IReadOnlyList<byte[]>? extraCertificates = null,
        PdfTimestampOptions? timestampOptions = null)
    {
        // Build DER-encoded SignedAttributes SET (EXPLICIT SET OF Attribute for signing)
        byte[] signedAttrsSetDer = EncodeSignedAttributes(cert, contentSha256, includeCadesSigningCertV2, signingTimeUtc);

        // Sign the DER-encoded SET of signed attributes
        byte[] signatureBytes;
        string sigAlgOid;
        using (RSA? rsa = cert.GetRSAPrivateKey())
        {
            if (rsa is not null)
            {
                signatureBytes = rsa.SignData(signedAttrsSetDer, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                sigAlgOid = OidSha256WithRsa;
            }
            else
            {
                using ECDsa? ecdsa = cert.GetECDsaPrivateKey();
                if (ecdsa is null)
                    throw new PdfFormatException("SIG-ALG", "Only RSA and ECDSA signing keys are supported.");
                signatureBytes = ecdsa.SignData(signedAttrsSetDer, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
                sigAlgOid = OidEcdsaWithSha256;
            }
        }

        // Optional PAdES-T RFC 3161 timestamp token over signatureBytes
        byte[]? timeStampTokenDer = timestampOptions is not null
            ? PdfTsaClient.RequestTimeStampToken(timestampOptions, signatureBytes)
            : null;

        // Convert SET tag (0x31) to context-specific IMPLICIT [0] constructed tag (0xA0) for SignerInfo.signedAttrs
        byte[] signedAttrsImplicit0 = (byte[])signedAttrsSetDer.Clone();
        signedAttrsImplicit0[0] = 0xA0;

        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence()) // ContentInfo
        {
            w.WriteObjectIdentifier(OidSignedData);
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true))) // [0] EXPLICIT SignedData
            {
                using (w.PushSequence()) // SignedData
                {
                    w.WriteInteger(1); // version = 1

                    // digestAlgorithms SET OF AlgorithmIdentifier
                    using (w.PushSetOf())
                    {
                        WriteAlgorithmIdentifier(w, OidSha256, writeNullParam: true);
                    }

                    // encapContentInfo (detached: no eContent)
                    using (w.PushSequence())
                    {
                        w.WriteObjectIdentifier(OidData);
                    }

                    // certificates [0] IMPLICIT CertificateSet (signing cert + deduplicated chain certs)
                    using (w.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                    {
                        var embeddedCerts = new List<byte[]> { cert.RawData };
                        w.WriteEncodedValue(cert.RawData);

                        if (extraCertificates is not null)
                        {
                            foreach (byte[] extraDer in extraCertificates)
                            {
                                if (extraDer is null || extraDer.Length == 0)
                                    continue;
                                bool duplicate = false;
                                foreach (byte[] existing in embeddedCerts)
                                {
                                    if (existing.AsSpan().SequenceEqual(extraDer))
                                    {
                                        duplicate = true;
                                        break;
                                    }
                                }
                                if (!duplicate)
                                {
                                    embeddedCerts.Add(extraDer);
                                    w.WriteEncodedValue(extraDer);
                                }
                            }
                        }
                    }

                    // signerInfos SET OF SignerInfo
                    using (w.PushSetOf())
                    {
                        using (w.PushSequence()) // SignerInfo
                        {
                            w.WriteInteger(1); // version = 1 (IssuerAndSerialNumber)

                            // sid IssuerAndSerialNumber
                            using (w.PushSequence())
                            {
                                w.WriteEncodedValue(cert.IssuerName.RawData);
                                // SerialNumber as positive big-endian ASN.1 INTEGER
                                byte[] serialBe = cert.GetSerialNumber();
                                Array.Reverse(serialBe);
                                w.WriteInteger(new System.Numerics.BigInteger(serialBe, isUnsigned: true, isBigEndian: true));
                            }

                            // digestAlgorithm
                            WriteAlgorithmIdentifier(w, OidSha256, writeNullParam: true);

                            // signedAttrs [0] IMPLICIT SignedAttributes
                            w.WriteEncodedValue(signedAttrsImplicit0);

                            // signatureAlgorithm
                            WriteAlgorithmIdentifier(w, sigAlgOid, writeNullParam: sigAlgOid is OidSha256WithRsa or OidRsaEncryption);

                            // signature OCTET STRING
                            w.WriteOctetString(signatureBytes);

                            // unsignedAttrs [1] IMPLICIT UnsignedAttributes (PAdES-T id-aa-signatureTimeStampToken)
                            if (timeStampTokenDer is not null)
                            {
                                using (w.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
                                {
                                    using (w.PushSequence()) // Attribute
                                    {
                                        w.WriteObjectIdentifier(OidSignatureTimeStampToken);
                                        using (w.PushSetOf()) // attrValues SET OF AttributeValue
                                        {
                                            w.WriteEncodedValue(timeStampTokenDer);
                                        }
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

    private static X509Certificate2 LoadSigningCertificate(PdfSignatureOptions options)
    {
        try
        {
            return new X509Certificate2(
                options.CertificatePfxBytes,
                options.CertificatePassword,
                X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (Exception ex)
        {
            throw new PdfFormatException(
                "SIG-CERT-INVALID",
                $"Failed to load signing certificate PFX: {ex.Message}",
                ex);
        }
    }

    private static byte[] EncodeSignedAttributes(
        X509Certificate2 cert,
        byte[] contentSha256,
        bool includeCadesSigningCertV2,
        DateTimeOffset signingTimeUtc)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSetOf())
        {
            // 1. contentType = id-data
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier(OidContentType);
                using (w.PushSetOf())
                    w.WriteObjectIdentifier(OidData);
            }

            // 2. signingTime (UTCTime)
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier(OidSigningTime);
                using (w.PushSetOf())
                    w.WriteUtcTime(signingTimeUtc);
            }

            // 3. messageDigest = SHA-256 of PDF byte ranges
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier(OidMessageDigest);
                using (w.PushSetOf())
                    w.WriteOctetString(contentSha256);
            }

            // 4. PAdES-B ESS signing-certificate-v2 (RFC 5035 §3)
            if (includeCadesSigningCertV2)
            {
                byte[] certHash = SHA256.HashData(cert.RawData);
                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier(OidSigningCertificateV2);
                    using (w.PushSetOf())
                    {
                        using (w.PushSequence()) // SigningCertificateV2
                        {
                            using (w.PushSequence()) // certs SEQUENCE OF ESSCertIDv2
                            {
                                using (w.PushSequence()) // ESSCertIDv2 (hashAlgorithm defaults to SHA-256)
                                {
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
