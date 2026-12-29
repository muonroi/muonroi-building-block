using System.Diagnostics.CodeAnalysis;
using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;
using Muonroi.Pdf.Internal.Writer;

namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// Unit tests for Track 2 security &amp; PAdES-T/LT capabilities:
/// ISO 32000-2 AES-256 V=5 R=6 encryption, RFC 3161 TSA / PAdES-T timestamps,
/// visible signature appearance Form XObjects, and PAdES-LT Document Security Store (<c>/DSS</c>).
/// </summary>
public sealed class CryptoAndPadesTltUnitTests
{
    // ── AES-256 V=5 R=6 (ISO 32000-2 §7.6.4) ──────────────────────────────────

    [Fact]
    public void Aes256Encryptor_PasswordVerificationAndFekRecovery_WorkForUserAndOwnerPasswords()
    {
        var opts = new PdfEncryptionOptions
        {
            Algorithm = PdfEncryptionAlgorithm.Aes256,
            UserPassword = "user-r6-secret",
            OwnerPassword = "owner-r6-secret",
            Permissions = PdfPermissions.Print | PdfPermissions.CopyContents
        };
        byte[] fileId = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];

        var encryptor = new PdfAes256Encryptor(opts, fileId);

        Assert.Equal("2.0", encryptor.RequiredPdfHeader);
        Assert.True(encryptor.EncryptMetadata);
        Assert.Equal(48, encryptor.UserHash.Length);
        Assert.Equal(48, encryptor.OwnerHash.Length);
        Assert.Equal(32, encryptor.UserEncryptedKey.Length);
        Assert.Equal(32, encryptor.OwnerEncryptedKey.Length);
        Assert.Equal(16, encryptor.Perms.Length);

        // User & owner password verification (Algorithm 11 / 12)
        Assert.True(encryptor.VerifyUserPassword("user-r6-secret"));
        Assert.False(encryptor.VerifyUserPassword("wrong-user-pwd"));
        Assert.False(encryptor.VerifyUserPassword("owner-r6-secret"));

        Assert.True(encryptor.VerifyOwnerPassword("owner-r6-secret"));
        Assert.False(encryptor.VerifyOwnerPassword("wrong-owner-pwd"));
        Assert.False(encryptor.VerifyOwnerPassword("user-r6-secret"));

        // Recover 32-byte FEK via Algorithm 2.A and verify it decrypts /Perms & encrypted streams
        byte[] recoveredFek = PdfAes256Encryptor.RecoverFileKeyWithUserPassword(
            "user-r6-secret", encryptor.UserHash, encryptor.UserEncryptedKey);
        Assert.Equal(32, recoveredFek.Length);

        // Decrypt /Perms with recovered FEK and verify ISO 32000-2 Algorithm 10 structure
        using (Aes aes = Aes.Create())
        {
            aes.Key = recoveredFek;
            byte[] permsPlain = aes.DecryptEcb(encryptor.Perms, PaddingMode.None);
            Assert.Equal(encryptor.PermissionInt, BitConverter.ToInt32(permsPlain, 0));
            Assert.Equal(0xFF, permsPlain[4]);
            Assert.Equal(0xFF, permsPlain[5]);
            Assert.Equal(0xFF, permsPlain[6]);
            Assert.Equal(0xFF, permsPlain[7]);
            Assert.Equal((byte)'T', permsPlain[8]);
            Assert.Equal((byte)'a', permsPlain[9]);
            Assert.Equal((byte)'d', permsPlain[10]);
            Assert.Equal((byte)'b', permsPlain[11]);
        }

        // Wrong password must fail FEK recovery
        var ex = Assert.Throws<PdfFormatException>(() =>
            PdfAes256Encryptor.RecoverFileKeyWithUserPassword(
                "wrong-password", encryptor.UserHash, encryptor.UserEncryptedKey));
        Assert.Equal("PDF-ENCRYPT-AUTH", ex.RuleId);
    }

    [Fact]
    public void Aes256Encryptor_EncryptDecryptRoundTripAndDictionaryFormat_AreSpecCompliant()
    {
        var opts = new PdfEncryptionOptions
        {
            Algorithm = PdfEncryptionAlgorithm.Aes256,
            UserPassword = "unicode-pwd-TiếngViệt",
            Permissions = PdfPermissions.Print | PdfPermissions.ExtractAccessibility
        };
        byte[] fileId = new byte[16];

        var encryptor = new PdfAes256Encryptor(opts, fileId);
        IPdfStreamEncryptor streamEncryptor = encryptor;

        string dict = streamEncryptor.BuildEncryptDictionary();
        Assert.Contains("/Filter /Standard /V 5 /R 6 /Length 256", dict, StringComparison.Ordinal);
        Assert.Contains("/CFM /AESV3", dict, StringComparison.Ordinal);
        Assert.Contains("/AuthEvent /DocOpen /Length 32", dict, StringComparison.Ordinal);
        Assert.Contains("/StmF /StdCF /StrF /StdCF /EncryptMetadata true", dict, StringComparison.Ordinal);
        Assert.Contains($"/O <{Convert.ToHexString(encryptor.OwnerHash)}>", dict, StringComparison.Ordinal);
        Assert.Contains($"/U <{Convert.ToHexString(encryptor.UserHash)}>", dict, StringComparison.Ordinal);
        Assert.Contains($"/OE <{Convert.ToHexString(encryptor.OwnerEncryptedKey)}>", dict, StringComparison.Ordinal);
        Assert.Contains($"/UE <{Convert.ToHexString(encryptor.UserEncryptedKey)}>", dict, StringComparison.Ordinal);
        Assert.Contains($"/Perms <{Convert.ToHexString(encryptor.Perms)}>", dict, StringComparison.Ordinal);

        // Round-trip various payload sizes (empty, short, exact 16-byte block, multi-block)
        byte[][] payloads =
        [
            Array.Empty<byte>(),
            Encoding.UTF8.GetBytes("Hello AES-256"),
            Encoding.ASCII.GetBytes("0123456789ABCDEF"),
            Encoding.UTF8.GetBytes(new string('A', 257))
        ];

        for (int i = 0; i < payloads.Length; i++)
        {
            byte[] encrypted = streamEncryptor.EncryptData(payloads[i], objectId: 10 + i);
            Assert.True(encrypted.Length >= 32);
            byte[] decrypted = streamEncryptor.DecryptData(encrypted, objectId: 10 + i);
            Assert.Equal(payloads[i], decrypted);
        }

        // IVs are random per encryption: identical inputs must not repeat ciphertext
        byte[] encObj5 = streamEncryptor.EncryptData(payloads[1], objectId: 5);
        byte[] encObj5Repeat = streamEncryptor.EncryptData(payloads[1], objectId: 5);
        byte[] encObj6 = streamEncryptor.EncryptData(payloads[1], objectId: 6);
        Assert.NotEqual(encObj5, encObj5Repeat);
        Assert.NotEqual(encObj5[..16], encObj6[..16]);

        // Direct decryption with recovered FEK (no per-object MD5 derivation in R=6)
        byte[] fek = PdfAes256Encryptor.RecoverFileKeyWithUserPassword(
            "unicode-pwd-TiếngViệt", encryptor.UserHash, encryptor.UserEncryptedKey);
        using Aes aes = Aes.Create();
        aes.Key = fek;
        byte[] directDecrypted = aes.DecryptCbc(encObj5.AsSpan(16), encObj5.AsSpan(0, 16), PaddingMode.PKCS7);
        Assert.Equal(payloads[1], directDecrypted);
    }

    [Fact]
    public void Aes128Encryptor_ImplementsIPdfStreamEncryptorContract()
    {
        IPdfStreamEncryptor enc = new PdfEncryptor(
            new PdfEncryptionOptions { UserPassword = "u1" },
            new byte[16]);

        Assert.Equal("1.7", enc.RequiredPdfHeader);
        Assert.True(enc.EncryptMetadata);
        Assert.Contains("/V 4 /R 4 /Length 128", enc.BuildEncryptDictionary(), StringComparison.Ordinal);

        byte[] plain = Encoding.UTF8.GetBytes("AES-128 contract check");
        byte[] cipher = enc.EncryptData(plain, objectId: 7);
        Assert.Equal(plain, enc.DecryptData(cipher, objectId: 7));
    }

    // ── RFC 3161 TSA Client & PAdES-T CMS Integration ─────────────────────────

    [Fact]
    public void TsaClient_BuildTimeStampRequestAndExtractToken_ProduceValidRfc3161Asn1()
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes("signature-value-payload"));
        byte[] nonce = [0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF];

        byte[] reqDer = PdfTsaClient.BuildTimeStampRequest(digest, nonce);

        // Parse TimeStampReq DER and assert every field per RFC 3161 §2.4.1
        var reader = new AsnReader(reqDer, AsnEncodingRules.DER);
        AsnReader seq = reader.ReadSequence();
        Assert.Equal(new BigInteger(1), seq.ReadInteger());

        AsnReader imprint = seq.ReadSequence();
        AsnReader algId = imprint.ReadSequence();
        Assert.Equal("2.16.840.1.101.3.4.2.1", algId.ReadObjectIdentifier());
        algId.ReadNull();
        Assert.Equal(digest, imprint.ReadOctetString());

        Assert.Equal(new BigInteger(nonce, isUnsigned: true, isBigEndian: true), seq.ReadInteger());
        Assert.True(seq.ReadBoolean());
        Assert.False(seq.HasData);

        // Round-trip TimeStampResp extraction (granted=0, grantedWithMods=1, rejection=2)
        using X509Certificate2 tsaCert = CreateSelfSignedRsaCert("CN=Muonroi Offline TSA");
        byte[] tokenDer = PdfTsaClient.BuildSelfSignedTestTimeStampToken(
            tsaCert, digest, new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.Zero));

        byte[] respGranted = PdfTsaClient.BuildTimeStampResponse(0, tokenDer);
        Assert.Equal(tokenDer, PdfTsaClient.ExtractTimeStampToken(respGranted));

        byte[] respWithMods = PdfTsaClient.BuildTimeStampResponse(1, tokenDer);
        Assert.Equal(tokenDer, PdfTsaClient.ExtractTimeStampToken(respWithMods));

        byte[] respRejected = PdfTsaClient.BuildTimeStampResponse(2);
        var ex = Assert.Throws<PdfFormatException>(() => PdfTsaClient.ExtractTimeStampToken(respRejected));
        Assert.Equal("SIG-TSA-FAILED", ex.RuleId);
    }

    [Fact]
    public void DigitalSigner_PadesT_EmbedsSignatureTimeStampTokenAndExtraCertsInCms()
    {
        using X509Certificate2 signerCert = CreateSelfSignedRsaCert("CN=Muonroi Invoice Signer");
        using X509Certificate2 intermediateCert = CreateSelfSignedRsaCert("CN=Muonroi Intermediate CA");
        using X509Certificate2 tsaCert = CreateSelfSignedRsaCert("CN=Muonroi Test TSA");

        var fixedTime = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var customProvider = new DelegateTsaProvider(digest =>
            PdfTsaClient.BuildSelfSignedTestTimeStampToken(tsaCert, digest, fixedTime));

        byte[] pdfHash = SHA256.HashData(Encoding.UTF8.GetBytes("mock-pdf-byte-ranges"));

        byte[] cmsDer = PdfDigitalSigner.BuildCmsSignedData(
            signerCert,
            pdfHash,
            includeCadesSigningCertV2: true,
            signingTimeUtc: fixedTime,
            extraCertificates: [intermediateCert.RawData, signerCert.RawData], // includes duplicate to verify dedup
            timestampOptions: new PdfTimestampOptions { CustomProvider = customProvider });

        // Inspect CMS SignedData: certificates [0] and SignerInfo.unsignedAttrs [1]
        var reader = new AsnReader(cmsDer, AsnEncodingRules.DER);
        AsnReader contentInfo = reader.ReadSequence();
        Assert.Equal(PdfTsaClient.OidSignedData, contentInfo.ReadObjectIdentifier());
        AsnReader explicit0 = contentInfo.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
        AsnReader signedData = explicit0.ReadSequence();

        _ = signedData.ReadInteger(); // version
        _ = signedData.ReadSetOf();   // digestAlgorithms
        _ = signedData.ReadSequence(); // encapContentInfo

        // certificates [0] IMPLICIT -> should contain exactly 2 unique certs (signer + intermediate)
        AsnReader certsSet = signedData.ReadSetOf(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
        int certCount = 0;
        while (certsSet.HasData)
        {
            _ = certsSet.ReadEncodedValue();
            certCount++;
        }
        Assert.Equal(2, certCount);

        // signerInfos -> SignerInfo
        AsnReader signerInfos = signedData.ReadSetOf();
        AsnReader signerInfo = signerInfos.ReadSequence();
        _ = signerInfo.ReadInteger();  // version
        _ = signerInfo.ReadSequence(); // sid
        _ = signerInfo.ReadSequence(); // digestAlgorithm
        _ = signerInfo.ReadEncodedValue(); // signedAttrs [0]
        _ = signerInfo.ReadSequence(); // signatureAlgorithm
        byte[] signatureBytes = signerInfo.ReadOctetString();

        // unsignedAttrs [1] IMPLICIT must exist and contain id-aa-signatureTimeStampToken
        Assert.True(signerInfo.HasData, "Expected unsignedAttrs [1] IMPLICIT for PAdES-T.");
        AsnReader unsignedAttrs = signerInfo.ReadSetOf(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true));
        AsnReader tsAttr = unsignedAttrs.ReadSequence();
        Assert.Equal(PdfDigitalSigner.OidSignatureTimeStampToken, tsAttr.ReadObjectIdentifier());
        AsnReader tsAttrValues = tsAttr.ReadSetOf();
        byte[] embeddedTokenDer = tsAttrValues.ReadEncodedValue().ToArray();

        // Verify embedded RFC 3161 TimeStampToken wraps id-ct-TSTInfo with SHA256(signatureBytes)
        var tokReader = new AsnReader(embeddedTokenDer, AsnEncodingRules.DER);
        AsnReader tokCi = tokReader.ReadSequence();
        Assert.Equal(PdfTsaClient.OidSignedData, tokCi.ReadObjectIdentifier());
        AsnReader tokExp0 = tokCi.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
        AsnReader tokSd = tokExp0.ReadSequence();
        Assert.Equal(new BigInteger(3), tokSd.ReadInteger());
        _ = tokSd.ReadSetOf(); // digestAlgorithms

        AsnReader encap = tokSd.ReadSequence();
        Assert.Equal(PdfTsaClient.OidTstInfo, encap.ReadObjectIdentifier());
        AsnReader eContentExp0 = encap.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true));
        byte[] tstInfoDer = eContentExp0.ReadOctetString();

        var tstReader = new AsnReader(tstInfoDer, AsnEncodingRules.DER);
        AsnReader tstSeq = tstReader.ReadSequence();
        Assert.Equal(new BigInteger(1), tstSeq.ReadInteger()); // TSTInfo version=1
        _ = tstSeq.ReadObjectIdentifier(); // policy OID
        AsnReader tstImprint = tstSeq.ReadSequence();
        _ = tstImprint.ReadSequence(); // SHA-256 algId
        byte[] imprintedDigest = tstImprint.ReadOctetString();

        Assert.Equal(SHA256.HashData(signatureBytes), imprintedDigest);

        // Verify ExtractSignerCommonName helper
        byte[] pfx = signerCert.Export(X509ContentType.Pfx, "pwd");
        string cn = PdfDigitalSigner.ExtractSignerCommonName(new PdfSignatureOptions
        {
            CertificatePfxBytes = pfx,
            CertificatePassword = "pwd"
        });
        Assert.Equal("Muonroi Invoice Signer", cn);
    }

    // ── Visible Signature Appearance Builder ──────────────────────────────────

    [Fact]
    public void SignatureAppearanceBuilder_EmitsUnicodeEmbeddedFontFormXObject()
    {
        var appearance = new PdfSignatureAppearance
        {
            Width = 220f,
            Height = 68f,
            Title = "Digitally Signed",
            AccentColor = "#0c6b6b",
            ShowSignerName = true,
            ShowReason = true,
            ShowLocation = true,
            ShowDate = true
        };
        var sigOpts = new PdfSignatureOptions
        {
            Reason = "Invoice (Approved)",
            Location = "Hồ Chí Minh, VN"
        };

        int nextId = 100;
        AppearanceBuildResult built = PdfSignatureAppearanceBuilder.Build(
            appearance,
            sigOpts,
            signerCommonName: "Nguyễn Văn Định",
            signedDateDisplay: "2026-06-15 12:00 UTC",
            reserveObjectId: () => nextId++);

        // /FormType 1 is the default and is omitted for size.
        Assert.Contains("/Type /XObject /Subtype /Form", built.FormDictPrefix, StringComparison.Ordinal);
        Assert.Contains("/BBox [0 0 220 68]", built.FormDictPrefix, StringComparison.Ordinal);
        // Embedded subset TrueType (Identity-H), not Type1 Helvetica transliteration.
        Assert.DoesNotContain("/Helvetica", built.FormDictPrefix, StringComparison.Ordinal);
        Assert.Contains(built.ExtraObjects, o => o.DictPrefix.Contains("/Subtype /Type0", StringComparison.Ordinal)
            && o.DictPrefix.Contains("/Encoding /Identity-H", StringComparison.Ordinal));
        Assert.Contains(built.ExtraObjects, o => o.DictPrefix.Contains("/Subtype /CIDFontType2", StringComparison.Ordinal));
        Assert.Contains(built.ExtraObjects, o => o.DictPrefix.Contains("/FontFile2", StringComparison.Ordinal));
        // ToUnicode CMap maps glyphs back to Vietnamese codepoints (e.g. U+1EC5, U+0110).
        string cmap = string.Concat(built.ExtraObjects
            .Where(o => o.StreamBytes is not null)
            .Select(o => Encoding.ASCII.GetString(o.StreamBytes!)));
        Assert.Contains("beginbfchar", cmap, StringComparison.Ordinal);

        string ops = Encoding.ASCII.GetString(built.ContentStream);
        Assert.Contains("re B", ops, StringComparison.Ordinal); // border + background fill
        Assert.Contains("re f", ops, StringComparison.Ordinal); // left accent bar
        Assert.Contains("> Tj", ops, StringComparison.Ordinal); // 2-byte GID hex text
        Assert.DoesNotContain("Nguyen Van Dinh", ops, StringComparison.Ordinal); // no ASCII transliteration
    }

    // ── PAdES-LT Document Security Store (/DSS) Builder ───────────────────────

    [Fact]
    [SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "ETSI EN 319 142-1 §5.4.2 mandates SHA-1 as the /VRI dictionary key hash.")]
    public void DssBuilder_EmitsDssCertsOcspsCrlsAndSha1KeyedVri()
    {
        byte[] cert1 = [0x30, 0x82, 0x01, 0x01];
        byte[] cert2 = [0x30, 0x82, 0x01, 0x02];
        byte[] ocsp1 = [0x30, 0x82, 0x02, 0x01];
        byte[] crl1 = [0x30, 0x82, 0x03, 0x01];
        byte[] primarySigCms = [0x30, 0x80, 0xAA, 0xBB, 0xCC, 0xDD];

        var ltv = new PdfLtvValidationData
        {
            ExtraCertificates = [cert1, cert2],
            OcspResponses = [ocsp1],
            Crls = [crl1]
        };

        Assert.True(PdfDssBuilder.HasValidationData(ltv));
        Assert.False(PdfDssBuilder.HasValidationData(new PdfLtvValidationData()));

        int nextId = 50;
        DssBuildResult result = PdfDssBuilder.Build(ltv, () => nextId++, primarySigCms);

        Assert.Equal(50, result.DssObjectId);
        Assert.Equal(4, result.StreamObjects.Count);
        Assert.Equal(51, result.StreamObjects[0].ObjectId);
        Assert.Equal(cert1, result.StreamObjects[0].RawDerBytes);
        Assert.Equal(52, result.StreamObjects[1].ObjectId);
        Assert.Equal(cert2, result.StreamObjects[1].RawDerBytes);
        Assert.Equal(53, result.StreamObjects[2].ObjectId);
        Assert.Equal(ocsp1, result.StreamObjects[2].RawDerBytes);
        Assert.Equal(54, result.StreamObjects[3].ObjectId);
        Assert.Equal(crl1, result.StreamObjects[3].RawDerBytes);

        string expectedVriKey = Convert.ToHexString(SHA1.HashData(primarySigCms));
        Assert.Contains("/Type /DSS", result.DssDictionary, StringComparison.Ordinal);
        Assert.Contains("/Certs [ 51 0 R 52 0 R ]", result.DssDictionary, StringComparison.Ordinal);
        Assert.Contains("/OCSPs [ 53 0 R ]", result.DssDictionary, StringComparison.Ordinal);
        Assert.Contains("/CRLs [ 54 0 R ]", result.DssDictionary, StringComparison.Ordinal);
        Assert.Contains($"/VRI << /{expectedVriKey} << /Type /VRI /Cert [ 51 0 R 52 0 R ] /OCSP [ 53 0 R ] /CRL [ 54 0 R ] >> >>",
            result.DssDictionary, StringComparison.Ordinal);

        // Without primarySigContentsDer, /VRI is omitted cleanly
        int nextId2 = 70;
        DssBuildResult withoutVri = PdfDssBuilder.Build(ltv, () => nextId2++, primarySigContentsDer: null);
        Assert.DoesNotContain("/VRI", withoutVri.DssDictionary, StringComparison.Ordinal);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static X509Certificate2 CreateSelfSignedRsaCert(string subjectName)
    {
        using RSA rsa = RSA.Create(2048);
        var req = new CertificateRequest(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private sealed class DelegateTsaProvider(Func<byte[], byte[]> callback) : IPdfTsaTokenProvider
    {
        public byte[] GetTimeStampToken(byte[] signatureSha256Digest) => callback(signatureSha256Digest);
    }
}
