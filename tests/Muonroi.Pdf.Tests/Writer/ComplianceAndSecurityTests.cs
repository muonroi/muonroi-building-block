using System.Formats.Asn1;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;
using Muonroi.Pdf.Internal.Writer;

namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// Cryptographic and structural verification for Wave 5 Enterprise PDF capabilities:
/// ISO 32000-1 AES-128 encryption, ISO 19005-2 PDF/A-2b conformance, and PAdES-B / PKCS#7 digital signatures.
/// </summary>
public sealed class ComplianceAndSecurityTests
{
    [Fact]
    public async Task Encryption_Aes128_EmitsEncryptDictAndRoundTripsEncryptedContentStream()
    {
        var encOpts = new PdfEncryptionOptions
        {
            UserPassword = "user-secret",
            OwnerPassword = "owner-secret",
            Permissions = PdfPermissions.Print | PdfPermissions.CopyContents
        };

        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><p>Confidential financial report</p></body></html>",
            new PdfRenderOptions { Encryption = encOpts });

        string ascii = Encoding.Latin1.GetString(pdf);
        Assert.Contains("/Encrypt ", ascii, StringComparison.Ordinal);
        Assert.Contains("/Filter /Standard /V 4 /R 4 /Length 128", ascii, StringComparison.Ordinal);
        Assert.Contains("/CFM /AESV2", ascii, StringComparison.Ordinal);
        Assert.Contains("/StmF /StdCF /StrF /StdCF", ascii, StringComparison.Ordinal);

        // Extract object 4 (Page 0 content stream) raw encrypted bytes
        byte[] encryptedStream = ExtractObjectStream(pdf, objectId: 4);
        Assert.True(encryptedStream.Length >= 32, "AES-128-CBC encrypted stream must include 16-byte IV + ciphertext.");

        // Raw encrypted stream must NOT be plain zlib
        Assert.ThrowsAny<Exception>(() => InflateZlib(encryptedStream));

        // Decrypt with correct user password -> inflates to valid PDF content operators.
        // File ID is random per document; read it from the trailer like a real reader.
        byte[] fileId = ExtractTrailerFileId(pdf);
        var decryptor = new PdfEncryptor(encOpts, fileId);
        byte[] decryptedCompressed = decryptor.DecryptData(encryptedStream, objectId: 4);
        string contentOps = Encoding.ASCII.GetString(InflateZlib(decryptedCompressed));
        Assert.Contains("BT", contentOps, StringComparison.Ordinal);
        Assert.Contains("Tj", contentOps, StringComparison.Ordinal);
        Assert.Contains("ET", contentOps, StringComparison.Ordinal);

        // Wrong password must fail decryption / inflate
        var wrongDecryptor = new PdfEncryptor(encOpts with { UserPassword = "wrong-password" }, fileId);
        Assert.ThrowsAny<Exception>(() =>
        {
            byte[] bad = wrongDecryptor.DecryptData(encryptedStream, objectId: 4);
            InflateZlib(bad);
        });
    }

    [Fact]
    public async Task PdfA2b_EmitsUncompressedXmpMetadataAndValidSrgbIccOutputIntent()
    {
        var metadata = new PdfDocumentMetadata
        {
            Title = "Hóa đơn GTGT 2026",
            Author = "Muonroi Corp",
            Subject = "Archival Invoice",
            Keywords = "pdf/a,invoice,vietnamese",
            Creator = "Muonroi Billing",
            Language = "vi-VN"
        };

        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><h1>Hóa đơn điện tử</h1><p>Lưu trữ dài hạn PDF/A-2b.</p></body></html>",
            new PdfRenderOptions
            {
                Conformance = PdfAConformance.PdfA2b,
                Metadata = metadata
            });

        string latin1 = Encoding.Latin1.GetString(pdf);
        string utf8 = Encoding.UTF8.GetString(pdf);

        // Catalog references Metadata, OutputIntents, and Lang
        Assert.Contains("/Metadata ", latin1, StringComparison.Ordinal);
        Assert.Contains("/OutputIntents [", latin1, StringComparison.Ordinal);
        Assert.Contains("/S /GTS_PDFA1", latin1, StringComparison.Ordinal);
        Assert.Contains("/OutputConditionIdentifier (sRGB IEC61966-2.1)", latin1, StringComparison.Ordinal);
        Assert.Contains("/Lang (vi-VN)", latin1, StringComparison.Ordinal);

        // Uncompressed XMP packet contains PDF/A-2b identification & UTF-8 Vietnamese title
        Assert.Contains("/Type /Metadata /Subtype /XML", latin1, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:part>2</pdfaid:part>", utf8, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:conformance>B</pdfaid:conformance>", utf8, StringComparison.Ordinal);
        Assert.Contains("Hóa đơn GTGT 2026", utf8, StringComparison.Ordinal);
        Assert.Contains("<pdf:Producer>Muonroi.Pdf</pdf:Producer>", utf8, StringComparison.Ordinal);

        // Unicode /Title in /Info dictionary is UTF-16BE hex with BOM FEFF
        Assert.Contains("/Title <FEFF", latin1, StringComparison.Ordinal);

        // Extract and validate ICC v2.1 sRGB OutputIntent profile stream
        Match iccMatch = Regex.Match(latin1, @"/DestOutputProfile (\d+) 0 R");
        Assert.True(iccMatch.Success, "Expected /DestOutputProfile reference in /OutputIntents.");
        int iccObjId = int.Parse(iccMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

        byte[] iccProfile = InflateZlib(ExtractObjectStream(pdf, iccObjId));
        Assert.True(iccProfile.Length >= 128, "ICC profile must contain at least 128-byte header.");
        Assert.Equal("mntrRGB XYZ ", Encoding.ASCII.GetString(iccProfile, 12, 12));
        Assert.Equal("acsp", Encoding.ASCII.GetString(iccProfile, 36, 4));
    }

    [Fact]
    public async Task PdfA2b_WithEncryption_ThrowsConflictException()
    {
        var ex = await Assert.ThrowsAsync<PdfFormatException>(async () =>
            await MPdf.RenderToBytesAsync(
                "<html><body><p>Conflict test</p></body></html>",
                new PdfRenderOptions
                {
                    Conformance = PdfAConformance.PdfA2b,
                    Encryption = new PdfEncryptionOptions { UserPassword = "secret" }
                }));

        Assert.Equal("PDFA-ENCRYPT-CONFLICT", ex.RuleId);
    }

    [Fact]
    public async Task DigitalSignature_RsaPadesB_ProducesCryptographicallyValidCadesSignature()
    {
        using RSA rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=Muonroi PDF Test Signer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        byte[] pfxBytes = cert.Export(X509ContentType.Pfx, "test-pfx-pwd");

        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><h1>Signed Contract</h1><p>PAdES-B ETSI.CAdES.detached verification.</p></body></html>",
            new PdfRenderOptions
            {
                Signature = new PdfSignatureOptions
                {
                    CertificatePfxBytes = pfxBytes,
                    CertificatePassword = "test-pfx-pwd",
                    FieldName = "ApprovalSig",
                    Reason = "Invoice Approved",
                    Location = "Ho Chi Minh City",
                    ContactInfo = "ops@muonroi.com",
                    UseCadesDetached = true
                }
            });

        string ascii = Encoding.Latin1.GetString(pdf);
        Assert.Contains("/AcroForm << /Fields [", ascii, StringComparison.Ordinal);
        Assert.Contains("/SigFlags 3", ascii, StringComparison.Ordinal);
        Assert.Contains("/SubFilter /ETSI.CAdES.detached", ascii, StringComparison.Ordinal);
        Assert.Contains("/T (ApprovalSig)", ascii, StringComparison.Ordinal);
        Assert.Contains("/Reason (Invoice Approved)", ascii, StringComparison.Ordinal);
        Assert.Contains("/Location (Ho Chi Minh City)", ascii, StringComparison.Ordinal);

        (byte[] pdfSha256, byte[] cmsDer) = ExtractByteRangeHashAndCms(pdf);
        ParsedCmsSignature parsed = ParseCmsSignedData(cmsDer);

        // 1. Message digest matches PDF byte-range SHA-256
        Assert.Equal(pdfSha256, parsed.MessageDigest);

        // 2. PAdES-B ESS signing-certificate-v2 hash matches signing certificate SHA-256
        Assert.NotNull(parsed.SigningCertV2Sha256);
        Assert.Equal(SHA256.HashData(cert.RawData), parsed.SigningCertV2Sha256);

        // 3. Cryptographic RSA PKCS#1 v1.5 signature over signedAttrs SET verifies cleanly
        using RSA pubRsa = cert.GetRSAPublicKey()!;
        Assert.True(
            pubRsa.VerifyData(parsed.SignedAttrsSetDer, parsed.SignatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
            "RSA cryptographic verification of CMS SignedData failed.");

        // 4. Tampering 1 byte of the PDF breaks the messageDigest check
        byte[] tampered = (byte[])pdf.Clone();
        tampered[10] ^= 0xFF;
        (byte[] tamperedSha256, _) = ExtractByteRangeHashAndCms(tampered);
        Assert.NotEqual(parsed.MessageDigest, tamperedSha256);
    }

    [Fact]
    public async Task DigitalSignature_EcdsaPkcs7_ProducesCryptographicallyValidSignature()
    {
        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=Muonroi ECDSA Test Signer", ecdsa, HashAlgorithmName.SHA256);
        using X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        byte[] pfxBytes = cert.Export(X509ContentType.Pfx, "ec-pwd");

        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><p>ECDSA PKCS#7 detached signature test.</p></body></html>",
            new PdfRenderOptions
            {
                Signature = new PdfSignatureOptions
                {
                    CertificatePfxBytes = pfxBytes,
                    CertificatePassword = "ec-pwd",
                    UseCadesDetached = false
                }
            });

        string ascii = Encoding.Latin1.GetString(pdf);
        Assert.Contains("/SubFilter /adbe.pkcs7.detached", ascii, StringComparison.Ordinal);

        (byte[] pdfSha256, byte[] cmsDer) = ExtractByteRangeHashAndCms(pdf);
        ParsedCmsSignature parsed = ParseCmsSignedData(cmsDer);

        Assert.Equal(pdfSha256, parsed.MessageDigest);
        Assert.Null(parsed.SigningCertV2Sha256);

        using ECDsa pubEc = cert.GetECDsaPublicKey()!;
        Assert.True(
            pubEc.VerifyData(parsed.SignedAttrsSetDer, parsed.SignatureBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence),
            "ECDSA cryptographic verification of CMS SignedData failed.");
    }

    // ── helpers ───────────────────────────────────────────────────────────────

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

    private static (byte[] PdfSha256, byte[] CmsDer) ExtractByteRangeHashAndCms(byte[] pdf)
    {
        string ascii = Encoding.Latin1.GetString(pdf);
        Match brMatch = Regex.Match(ascii, @"/ByteRange \[(\d+) (\d+) (\d+) (\d+)\]");
        Assert.True(brMatch.Success, "Expected populated /ByteRange [o1 l1 o2 l2] in signed PDF.");

        int o1 = int.Parse(brMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        int l1 = int.Parse(brMatch.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        int o2 = int.Parse(brMatch.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        int l2 = int.Parse(brMatch.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(0, o1);
        Assert.Equal((byte)'<', pdf[l1]);
        Assert.Equal((byte)'>', pdf[o2 - 1]);
        Assert.Equal(pdf.Length, o2 + l2);

        byte[] hash;
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            hasher.AppendData(pdf, o1, l1);
            hasher.AppendData(pdf, o2, l2);
            hash = hasher.GetHashAndReset();
        }

        string hexContents = Encoding.ASCII.GetString(pdf, l1 + 1, (o2 - 1) - (l1 + 1)).TrimEnd('0');
        if (hexContents.Length % 2 != 0) hexContents += "0";
        // Trim exact DER outer SEQUENCE length using AsnReader
        byte[] paddedDer = Convert.FromHexString(hexContents.PadRight(hexContents.Length + 8, '0'));
        var outerReader = new AsnReader(paddedDer, AsnEncodingRules.DER);
        byte[] exactDer = outerReader.ReadEncodedValue().ToArray();

        return (hash, exactDer);
    }

    private sealed record ParsedCmsSignature(
        byte[] MessageDigest,
        byte[]? SigningCertV2Sha256,
        byte[] SignedAttrsSetDer,
        byte[] SignatureBytes);

    private static byte[] ExtractTrailerFileId(byte[] pdf)
    {
        string ascii = Encoding.Latin1.GetString(pdf);
        Match m = Regex.Match(ascii, @"/ID \[<([0-9A-Fa-f]{32})>");
        Assert.True(m.Success, "trailer /ID not found");
        return Convert.FromHexString(m.Groups[1].Value);
    }

    private static ParsedCmsSignature ParseCmsSignedData(byte[] cmsDer)
    {
        var r = new AsnReader(cmsDer, AsnEncodingRules.DER);
        AsnReader contentInfo = r.ReadSequence();
        Assert.Equal("1.2.840.113549.1.7.2", contentInfo.ReadObjectIdentifier()); // id-signedData

        AsnReader explicit0 = contentInfo.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
        AsnReader signedData = explicit0.ReadSequence();
        signedData.ReadInteger(); // version
        signedData.ReadSetOf();   // digestAlgorithms
        signedData.ReadSequence(); // encapContentInfo
        signedData.ReadSetOf(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)); // certificates

        AsnReader signerInfos = signedData.ReadSetOf();
        AsnReader signerInfo = signerInfos.ReadSequence();
        signerInfo.ReadInteger();  // version
        signerInfo.ReadSequence(); // sid
        signerInfo.ReadSequence(); // digestAlgorithm

        // Read signedAttrs [0] IMPLICIT as raw bytes and flip tag 0xA0 -> 0x31 (SET) for verification
        byte[] signedAttrsRaw = signerInfo.ReadEncodedValue().ToArray();
        Assert.Equal(0xA0, signedAttrsRaw[0]);
        byte[] signedAttrsSetDer = (byte[])signedAttrsRaw.Clone();
        signedAttrsSetDer[0] = 0x31;

        signerInfo.ReadSequence(); // signatureAlgorithm
        byte[] sigBytes = signerInfo.ReadOctetString();

        // Parse attributes inside signedAttrs SET
        byte[]? messageDigest = null;
        byte[]? signingCertV2Hash = null;
        var attrReader = new AsnReader(signedAttrsSetDer, AsnEncodingRules.DER).ReadSetOf();
        while (attrReader.HasData)
        {
            AsnReader attr = attrReader.ReadSequence();
            string oid = attr.ReadObjectIdentifier();
            AsnReader vals = attr.ReadSetOf();
            if (oid == "1.2.840.113549.1.9.4") // messageDigest
            {
                messageDigest = vals.ReadOctetString();
            }
            else if (oid == "1.2.840.113549.1.9.16.2.47") // signing-certificate-v2
            {
                AsnReader scv2 = vals.ReadSequence();
                AsnReader certs = scv2.ReadSequence();
                AsnReader essCertIdV2 = certs.ReadSequence();
                signingCertV2Hash = essCertIdV2.ReadOctetString();
            }
        }

        Assert.NotNull(messageDigest);
        return new ParsedCmsSignature(messageDigest!, signingCertV2Hash, signedAttrsSetDer, sigBytes);
    }
}
