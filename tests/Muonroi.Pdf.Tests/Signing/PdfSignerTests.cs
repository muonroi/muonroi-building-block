using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;
using Muonroi.Pdf.Abstractions.Manipulation;
using Muonroi.Pdf.Internal.Writer;
using Muonroi.Pdf.Manipulation;

namespace Muonroi.Pdf.Tests.Signing;

/// <summary>
/// Existing-PDF incremental signing vs iText-class features: sequential
/// multi-signature, Vietnamese Unicode appearance, PFX chain + online
/// OCSP/CRL DSS, external HSM signing, verification, DocMDP/field lock,
/// DocTimeStamp (PAdES-LTA), SHA-384/512 + RSA-PSS.
/// </summary>
public sealed class PdfSignerTests
{
    private const string PfxPassword = "test-pfx-pwd";

    // 1x1 red PNG.
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEklEQVR4nGM4wMDA0KUFwkAWABWSAulmdbOYAAAAAElFTkSuQmCC");

    private static async Task<byte[]> RenderBasePdfAsync()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><h1>Hợp đồng dịch vụ</h1><p>Nội dung cần ký số hai lần.</p></body></html>",
            new PdfRenderOptions());
        return pdf;
    }

    /// <summary>
    /// Raw file text plus every indirect object's dictionary serialized.
    /// Signing revisions pack non-stream objects into a compressed object
    /// stream, so structural assertions must look at parsed objects, not
    /// just raw bytes.
    /// </summary>
    private static string AllObjectText(byte[] pdf)
    {
        var sb = new StringBuilder(Encoding.Latin1.GetString(pdf));
        PdfDocumentReader reader = PdfDocumentReader.Open(pdf, new PdfManipulationLimits());
        for (int number = 1; number <= reader.MaxObjectNumber; number++)
        {
            PdfValue value = reader.GetObject(number);
            PdfValue dictOrValue = value is PdfStream stream ? stream.Dict : value;
            sb.Append('\n').Append(Encoding.Latin1.GetString(
                PdfObjectWriter.SerializeValue(dictOrValue)));
        }
        return sb.ToString();
    }

    private static (byte[] Pfx, X509Certificate2 Cert, RSA Rsa) CreateSelfSignedPfx(string cn)
    {
        RSA rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature, critical: true));
        X509Certificate2 cert = req.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return (cert.Export(X509ContentType.Pfx, PfxPassword), cert, rsa);
    }

    [Fact]
    public async Task SignExistingPdf_TwiceSequentially_PreservesPriorSignatureAndVerifiesBoth()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx1, X509Certificate2 cert1, RSA rsa1) = CreateSelfSignedPfx("Nguyễn Văn Định");
        (byte[] pfx2, X509Certificate2 cert2, RSA rsa2) = CreateSelfSignedPfx("Trần Thị Mai");
        using (cert1) using (cert2) using (rsa1) using (rsa2)
        {
            byte[] signed1 = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx1,
                CertificatePassword = PfxPassword,
                FieldName = "Signature1",
                Reason = "Phê duyệt hợp đồng",
                Location = "Hồ Chí Minh",
                Appearance = PdfSignatureAppearance.Vietnamese(y: 700f)
            });
            // Incremental: original bytes are a strict prefix.
            Assert.True(signed1.Length > pdf.Length);
            Assert.True(signed1.AsSpan(0, pdf.Length).SequenceEqual(pdf));

            byte[] signed2 = await PdfSigner.SignAsync(signed1, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx2,
                CertificatePassword = PfxPassword,
                FieldName = "Signature2",
                Reason = "Ký xác nhận",
                Appearance = new PdfSignatureAppearance
                {
                    X = 320f, Y = 700f, Width = 230f, Height = 64f,
                    Title = "Đã ký xác nhận",
                    TextColor = "#0c6b6b"
                }
            });
            Assert.True(signed2.AsSpan(0, signed1.Length).SequenceEqual(signed1));

            PdfSignatureVerificationResult result = PdfSigner.Verify(signed2);
            Assert.Equal(2, result.Signatures.Count);
            Assert.True(result.AllIntegrityValid,
                string.Join("; ", result.Signatures.SelectMany(s => s.Errors)));
            PdfSignatureInfo first = result.Signatures[0];
            PdfSignatureInfo second = result.Signatures[1];
            Assert.Equal("Signature1", first.FieldName);
            Assert.Equal("Signature2", second.FieldName);
            Assert.Contains("Nguyễn Văn Định", first.SignerSubject, StringComparison.Ordinal);
            Assert.False(first.CoversWholeDocument);   // later revision exists
            Assert.True(second.CoversWholeDocument);
            Assert.Equal(signed1.Length, first.RevisionLength);
            Assert.Equal(PdfSignatureChainStatus.UntrustedRoot, first.ChainStatus);

            // Tampering with the first revision (inside the embedded font stream,
            // structure intact) breaks the first signature digest.
            byte[] tampered = (byte[])signed2.Clone();
            int fontStream = Encoding.Latin1.GetString(signed2)
                .IndexOf("/Length1", pdf.Length, StringComparison.Ordinal);
            int streamData = Encoding.Latin1.GetString(signed2)
                .IndexOf("stream\n", fontStream, StringComparison.Ordinal) + 7;
            tampered[streamData + 20] ^= 0xFF;
            PdfSignatureVerificationResult tamperedResult = PdfSigner.Verify(tampered);
            Assert.False(tamperedResult.Signatures[0].DocumentDigestValid);
            Assert.False(tamperedResult.AllIntegrityValid);
        }
    }

    [Fact]
    public async Task SignExistingPdf_VietnameseAppearance_EmbedsIdentityHFontAndImage()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("Lê Hoàng Nam");
        using (cert) using (rsa)
        {
            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx,
                CertificatePassword = PfxPassword,
                FieldName = "VnSig",
                Appearance = PdfSignatureAppearance.Vietnamese(y: 680f) with
                {
                    ImageBytes = OnePixelPng,
                    ImageOpacity = 0.85f,
                    TickOpacity = 0.9f,
                    TextLines =
                    [
                        new PdfSignatureTextLine { Text = "Ký bởi: Lê Hoàng Nam", Bold = true, FontSize = 9f, Color = "#c00000" },
                        new PdfSignatureTextLine { Text = "Ngày ký: 29/12/2026", FontSize = 8f, Color = "#c00000" },
                        new PdfSignatureTextLine { Text = "Chứng thư số: VNPT-CA", FontSize = 7.5f, Color = "#c00000" }
                    ]
                }
            });

            string ascii = AllObjectText(signed);
            Assert.Contains("/Encoding /Identity-H", ascii, StringComparison.Ordinal);
            Assert.Contains("/Subtype /CIDFontType2", ascii, StringComparison.Ordinal);
            Assert.Contains("/FontFile2", ascii, StringComparison.Ordinal);
            Assert.Contains("/Subtype /Image", ascii, StringComparison.Ordinal);
            Assert.Contains("/ExtGState", ascii, StringComparison.Ordinal);
            Assert.Contains("/ca 0.85", ascii, StringComparison.Ordinal);
            // Reason/name strings keep Vietnamese via UTF-16BE hex.
            Assert.True(PdfSigner.Verify(signed).AllIntegrityValid);
        }
    }

    [Fact]
    public async Task SignExistingPdf_PfxFullChain_AllCertificatesEmbeddedInCms()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx, List<X509Certificate2> chain, List<RSA> keys) = CreateChainPfx();
        try
        {
            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx,
                CertificatePassword = PfxPassword,
                FieldName = "ChainSig",
                LtvValidationData = new PdfLtvValidationData()
            });
            PdfSignatureVerificationResult result = PdfSigner.Verify(signed);
            Assert.True(result.AllIntegrityValid,
                string.Join("; ", result.Signatures.SelectMany(s => s.Errors)));
            PdfSignatureInfo info = Assert.Single(result.Signatures);
            Assert.Equal(3, info.CertificateChainSubjects.Count);
            Assert.Contains(info.CertificateChainSubjects, s => s.Contains("Leaf Signer", StringComparison.Ordinal));
            Assert.Contains(info.CertificateChainSubjects, s => s.Contains("Intermediate CA", StringComparison.Ordinal));
            Assert.Contains(info.CertificateChainSubjects, s => s.Contains("Root CA", StringComparison.Ordinal));
            Assert.True(info.HasDocumentSecurityStore);
            string ascii = AllObjectText(signed);
            Assert.Contains("/Type /DSS", ascii, StringComparison.Ordinal);
            Assert.Contains("/VRI", ascii, StringComparison.Ordinal);
        }
        finally
        {
            foreach (X509Certificate2 c in chain) c.Dispose();
            foreach (RSA k in keys) k.Dispose();
        }
    }

    [Fact]
    public async Task SignExistingPdf_OnlineRevocationFetch_EmbedsOcspCrlAndIssuerInDss()
    {
        byte[] pdf = await RenderBasePdfAsync();
        // Leaf carries AIA (OCSP + caIssuers) and CDP extensions; PFX holds only the leaf.
        (byte[] pfx, X509Certificate2 leaf, X509Certificate2 intermediate,
            X509Certificate2 root, List<RSA> keys) = CreateChainWithRevocationExtensions();
        try
        {
            byte[] ocspResponse = BuildFakeOcspResponse();
            byte[] crl = BuildFakeCrl();
            var handler = new FakeRevocationHandler(ocspResponse, crl, intermediate.RawData);
            using var http = new HttpClient(handler);

            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx,
                CertificatePassword = PfxPassword,
                FieldName = "LtvSig",
                FetchRevocationOnline = true,
                RevocationFetch = new PdfRevocationFetchOptions { HttpClient = http }
            });

            Assert.True(handler.OcspRequested, "OCSP responder was not called");
            Assert.True(handler.CrlRequested, "CRL distribution point was not called");
            Assert.True(handler.IssuerRequested, "AIA caIssuers was not called");
            string ascii = AllObjectText(signed);
            Assert.Contains("/Type /DSS", ascii, StringComparison.Ordinal);
            Assert.Contains("/OCSPs", ascii, StringComparison.Ordinal);
            Assert.Contains("/CRLs", ascii, StringComparison.Ordinal);
            PdfSignatureVerificationResult result = PdfSigner.Verify(signed);
            Assert.True(result.AllIntegrityValid,
                string.Join("; ", result.Signatures.SelectMany(s => s.Errors)));
            // Chain completed online: leaf + intermediate (+root if fetched chain includes it).
            Assert.True(result.Signatures[0].CertificateChainSubjects.Count >= 2);
        }
        finally
        {
            leaf.Dispose(); intermediate.Dispose(); root.Dispose();
            foreach (RSA k in keys) k.Dispose();
        }
    }

    [Fact]
    public async Task ExternalSigning_OneShotAndTwoPhase_Verify()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] _, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("HSM Signer");
        using (cert) using (rsa)
        {
            var external = new SimulatedHsm(cert, rsa);
            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                ExternalSignature = external,
                FieldName = "HsmSig",
                Reason = "Ký bằng HSM"
            });
            Assert.True(PdfSigner.Verify(signed).AllIntegrityValid);

            // Two-phase: prepare -> sign digest externally -> complete.
            PdfPreparedSignature prepared = await PdfSigner.PrepareExternalSignatureAsync(
                pdf, new PdfSignatureOptions
                {
                    ExternalCertificateChainDer = [cert.RawData],
                    FieldName = "DeferredSig",
                    HashAlgorithm = PdfSignatureHashAlgorithm.Sha384
                });
            Assert.Equal(48, prepared.DocumentDigest.Length);
            Assert.Equal(48, prepared.DigestToSign.Length);
            byte[] signature = rsa.SignData(prepared.DataToSign,
                HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1);
            byte[] completed = await PdfSigner.CompleteExternalSignatureAsync(prepared, signature);
            PdfSignatureVerificationResult result = PdfSigner.Verify(completed);
            Assert.True(result.AllIntegrityValid,
                string.Join("; ", result.Signatures.SelectMany(s => s.Errors)));
            Assert.Equal("DeferredSig", result.Signatures[0].FieldName);
        }
    }

    [Fact]
    public async Task Certification_DocMdpAndFieldLock_EmittedAndVerified()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("Certifier");
        using (cert) using (rsa)
        {
            byte[] certified = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx,
                CertificatePassword = PfxPassword,
                FieldName = "CertSig",
                CertificationLevel = PdfCertificationLevel.FormFillAndSign,
                FieldLockAction = PdfFieldLockAction.Include,
                LockedFieldNames = ["Amount", "SignerName"]
            });
            string ascii = AllObjectText(certified);
            Assert.Contains("/Perms << /DocMDP", ascii, StringComparison.Ordinal);
            Assert.Contains("/TransformMethod /DocMDP", ascii, StringComparison.Ordinal);
            Assert.Contains("/P 2", ascii, StringComparison.Ordinal);
            Assert.Contains("/Type /SigFieldLock /Action /Include", ascii, StringComparison.Ordinal);
            Assert.Contains("/TransformMethod /FieldMDP", ascii, StringComparison.Ordinal);

            PdfSignatureInfo info = Assert.Single(PdfSigner.Verify(certified).Signatures);
            Assert.Equal(PdfCertificationLevel.FormFillAndSign, info.CertificationLevel);
            Assert.True(info.IntegrityValid);

            // Certification on a second signature is rejected.
            PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(async () =>
                await PdfSigner.SignAsync(certified, new PdfSignatureOptions
                {
                    CertificatePfxBytes = pfx,
                    CertificatePassword = PfxPassword,
                    FieldName = "SecondCert",
                    CertificationLevel = PdfCertificationLevel.NoChanges
                }));
            Assert.Equal("SIG-CERTIFY-NOT-FIRST", ex.RuleId);
        }
    }

    [Fact]
    public async Task DocTimeStamp_PadesLta_AppendsAndVerifies()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("LTA Signer");
        using RSA tsaRsa = RSA.Create(2048);
        var tsaReq = new CertificateRequest("CN=Test TSA", tsaRsa,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 tsaCert = tsaReq.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        using (cert) using (rsa)
        {
            var tsaProvider = new AsyncTestTsaProvider(tsaCert);
            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx,
                CertificatePassword = PfxPassword,
                FieldName = "LtaSig",
                Timestamp = new PdfTimestampOptions { AsyncCustomProvider = tsaProvider }
            });
            PdfSignatureInfo withTs = Assert.Single(PdfSigner.Verify(signed).Signatures);
            Assert.NotNull(withTs.TimestampTimeUtc);
            Assert.True(withTs.TimestampImprintValid);
            Assert.True(withTs.IntegrityValid);

            byte[] stamped = await PdfSigner.AddDocTimeStampAsync(signed, new PdfDocTimeStampOptions
            {
                Timestamp = new PdfTimestampOptions { AsyncCustomProvider = tsaProvider }
            });
            string ascii = AllObjectText(stamped);
            Assert.Contains("/Type /DocTimeStamp", ascii, StringComparison.Ordinal);
            Assert.Contains("/SubFilter /ETSI.RFC3161", ascii, StringComparison.Ordinal);

            PdfSignatureVerificationResult result = PdfSigner.Verify(stamped);
            Assert.Equal(2, result.Signatures.Count);
            Assert.True(result.AllIntegrityValid,
                string.Join("; ", result.Signatures.SelectMany(s => s.Errors)));
            PdfSignatureInfo docTs = result.Signatures[1];
            Assert.True(docTs.IsDocTimeStamp);
            Assert.True(docTs.CoversWholeDocument);
            Assert.NotNull(docTs.TimestampTimeUtc);
            Assert.False(result.Signatures[0].CoversWholeDocument);
        }
    }

    [Theory]
    [InlineData(PdfSignatureHashAlgorithm.Sha384, PdfRsaSignaturePadding.Pkcs1)]
    [InlineData(PdfSignatureHashAlgorithm.Sha512, PdfRsaSignaturePadding.Pss)]
    [InlineData(PdfSignatureHashAlgorithm.Sha256, PdfRsaSignaturePadding.Pss)]
    public async Task HashAlgorithmsAndRsaPss_Verify(
        PdfSignatureHashAlgorithm hash, PdfRsaSignaturePadding padding)
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("Alg Signer");
        using (cert) using (rsa)
        {
            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx,
                CertificatePassword = PfxPassword,
                FieldName = "AlgSig",
                HashAlgorithm = hash,
                RsaPadding = padding,
                ContentsPlaceholderBytes = 8192
            });
            PdfSignatureVerificationResult result = PdfSigner.Verify(signed);
            Assert.True(result.AllIntegrityValid,
                string.Join("; ", result.Signatures.SelectMany(s => s.Errors)));
        }
    }

    [Fact]
    public async Task AutoSizedPlaceholder_AndStrippedAppearanceFont_ShrinkSignedPdf()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("Nguyễn Văn Định");
        using (cert) using (rsa)
        {
            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx,
                CertificatePassword = PfxPassword,
                FieldName = "Signature1",
                Reason = "Phê duyệt hợp đồng",
                Location = "Hồ Chí Minh",
                Appearance = PdfSignatureAppearance.Vietnamese(y: 700f)
            });
            Assert.True(PdfSigner.Verify(signed).AllIntegrityValid);
            // Was ~67.6 KB for this fixture with the fixed 16 KiB placeholder
            // and unstripped appearance fonts; auto-sizing + stripping must
            // keep the whole signed file well under 32 KB.
            Assert.True(signed.Length < 32 * 1024, $"signed size {signed.Length}");
            // /Contents gap (hex placeholder) is estimate-sized, not 32 KiB.
            PdfSignatureInfo info = Assert.Single(PdfSigner.Verify(signed).Signatures);
            long contentsGap = info.ByteRange[2] - info.ByteRange[1];
            Assert.True(contentsGap < 4096, $"contents gap {contentsGap}");
            // Revision uses an object stream + xref stream.
            string raw = Encoding.Latin1.GetString(signed);
            Assert.Contains("/ObjStm", raw, StringComparison.Ordinal);
            Assert.Contains("/XRef", raw, StringComparison.Ordinal);
            // Appearance font subsets carry no hinting/name tables.
            foreach (byte[] font in AppearanceFontStreams(pdf, signed))
            {
                var tags = FontTableTags(font);
                Assert.DoesNotContain("name", tags);
                Assert.DoesNotContain("fpgm", tags);
                Assert.DoesNotContain("prep", tags);
                Assert.DoesNotContain("cvt ", tags);
                Assert.Contains("glyf", tags);
            }
            Assert.Equal(2, AppearanceFontStreams(pdf, signed).Count);
        }
    }

    [Fact]
    public async Task ExplicitPlaceholder_IsHonoredExactly()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("Explicit Size");
        using (cert) using (rsa)
        {
            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx,
                CertificatePassword = PfxPassword,
                ContentsPlaceholderBytes = 8192
            });
            PdfSignatureInfo info = Assert.Single(PdfSigner.Verify(signed).Signatures);
            Assert.Equal(8192 * 2 + 2, info.ByteRange[2] - info.ByteRange[1]);
            Assert.True(info.IntegrityValid);
        }
    }

    [Fact]
    public async Task SecondSignature_ReusesAppearanceFonts()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx1, X509Certificate2 cert1, RSA rsa1) = CreateSelfSignedPfx("Nguyễn Văn Định");
        (byte[] pfx2, X509Certificate2 cert2, RSA rsa2) = CreateSelfSignedPfx("Trần Thị Mai");
        using (cert1) using (cert2) using (rsa1) using (rsa2)
        {
            byte[] signed1 = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx1,
                CertificatePassword = PfxPassword,
                FieldName = "Signature1",
                Reason = "Phê duyệt hợp đồng",
                Appearance = PdfSignatureAppearance.Vietnamese(y: 700f)
            });
            // Earlier appearance fonts are discoverable with Vietnamese glyphs.
            PdfDocumentReader reader = PdfDocumentReader.Open(signed1, new PdfManipulationLimits());
            var existing = PdfSigner.CollectExistingAppearanceFonts(reader);
            Assert.True(existing.Count >= 2);
            Assert.Contains(existing, f => f.CpToGid.ContainsKey('ý'));
            Assert.Contains(existing, f => f.CpToGid.ContainsKey('Đ'));

            byte[] signed2 = await PdfSigner.SignAsync(signed1, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx2,
                CertificatePassword = PfxPassword,
                FieldName = "Signature2",
                Reason = "Ký xác nhận",
                Appearance = PdfSignatureAppearance.Vietnamese(x: 320f, y: 700f)
            });
            Assert.True(PdfSigner.Verify(signed2).AllIntegrityValid);
            // Reuse: the second revision is smaller than the first.
            Assert.True(signed2.Length - signed1.Length < signed1.Length - pdf.Length,
                $"delta1 {signed1.Length - pdf.Length}, delta2 {signed2.Length - signed1.Length}");
        }
    }

    [Fact]
    public async Task SingleWeightAppearance_EmbedsOnlyThatWeight()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("Lê Hoàng Nam");
        using (cert) using (rsa)
        {
            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx,
                CertificatePassword = PfxPassword,
                Appearance = new PdfSignatureAppearance
                {
                    Y = 700f,
                    TextLines =
                    [
                        new PdfSignatureTextLine { Text = "Ký bởi: Lê Hoàng Nam", Bold = false },
                        new PdfSignatureTextLine { Text = "Ngày ký: 29/12/2026", Bold = false }
                    ]
                }
            });
            Assert.True(PdfSigner.Verify(signed).AllIntegrityValid);
            Assert.Single(AppearanceFontStreams(pdf, signed));
        }
    }

    [Fact]
    public async Task OversizedExternalSignature_GrowsPlaceholderAndRetries()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] _, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("Padded HSM");
        using (cert) using (rsa)
        {
            // Signature value far larger than the estimate (e.g. an HSM that
            // returns a wrapped/padded value): auto-sizing must grow + retry
            // instead of failing with SIG-OVERFLOW.
            var padded = new PaddedHsm(cert, rsa, paddingBytes: 4096);
            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                ExternalSignature = padded,
                FieldName = "PaddedSig"
            });
            PdfSignatureInfo info = Assert.Single(PdfSigner.Verify(signed).Signatures);
            Assert.True(info.DocumentDigestValid);
            Assert.True(info.ByteRange[2] - info.ByteRange[1] > 8192);
        }
    }

    [Fact]
    public async Task Dss_DuplicateCertificates_StoredOnce()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("DSS Dedupe");
        using (cert) using (rsa)
        {
            byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
            {
                CertificatePfxBytes = pfx,
                CertificatePassword = PfxPassword,
                LtvValidationData = new PdfLtvValidationData
                {
                    ExtraCertificates = [cert.RawData, cert.RawData, cert.RawData]
                }
            });
            Assert.True(PdfSigner.Verify(signed).AllIntegrityValid);
            PdfDocumentReader reader = PdfDocumentReader.Open(signed, new PdfManipulationLimits());
            PdfDict dss = reader.Resolve(reader.Catalog.Get("DSS") ?? new PdfNull()) as PdfDict
                ?? throw new InvalidOperationException("DSS missing");
            PdfArray certs = reader.Resolve(dss.Get("Certs") ?? new PdfNull()) as PdfArray
                ?? throw new InvalidOperationException("DSS Certs missing");
            Assert.Single(certs.Items);
        }
    }

    private static List<byte[]> AppearanceFontStreams(byte[] basePdf, byte[] signedPdf)
    {
        int baseMax = PdfDocumentReader.Open(basePdf, new PdfManipulationLimits()).MaxObjectNumber;
        PdfDocumentReader reader = PdfDocumentReader.Open(signedPdf, new PdfManipulationLimits());
        var fonts = new List<byte[]>();
        for (int number = baseMax + 1; number <= reader.MaxObjectNumber; number++)
        {
            if (reader.GetObject(number) is PdfStream stream
                && stream.Dict.Get("Length1") is not null)
                fonts.Add(reader.DecodeStream(stream));
        }
        return fonts;
    }

    private static HashSet<string> FontTableTags(byte[] font)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        int numTables = (font[4] << 8) | font[5];
        for (int i = 0; i < numTables; i++)
            tags.Add(Encoding.ASCII.GetString(font, 12 + i * 16, 4));
        return tags;
    }

    private sealed class PaddedHsm(X509Certificate2 cert, RSA rsa, int paddingBytes)
        : IExternalSignature
    {
        public IReadOnlyList<byte[]> CertificateChainDer { get; } = [cert.RawData];

        public Task<byte[]> SignAsync(ReadOnlyMemory<byte> dataToSign,
            PdfSignatureHashAlgorithm hashAlgorithm, PdfRsaSignaturePadding rsaPadding,
            CancellationToken cancellationToken = default)
        {
            byte[] signature = rsa.SignData(dataToSign.Span,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return Task.FromResult(signature.Concat(new byte[paddingBytes]).ToArray());
        }
    }

    [Fact]
    public async Task EcdsaSigner_AutoSizedPlaceholder_Verifies()
    {
        byte[] pdf = await RenderBasePdfAsync();
        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=ECDSA Signer", ecdsa,
            HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature, critical: true));
        using X509Certificate2 cert = req.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        byte[] pfx = cert.Export(X509ContentType.Pfx, PfxPassword);
        byte[] signed = await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
        {
            CertificatePfxBytes = pfx,
            CertificatePassword = PfxPassword,
            Appearance = PdfSignatureAppearance.Vietnamese(y: 700f)
        });
        Assert.True(PdfSigner.Verify(signed).AllIntegrityValid,
            string.Join("; ", PdfSigner.Verify(signed).Signatures.SelectMany(x => x.Errors)));
        PdfSignatureInfo info = Assert.Single(PdfSigner.Verify(signed).Signatures);
        Assert.True(info.ByteRange[2] - info.ByteRange[1] < 4096);
    }

    [Fact]
    public async Task PlaceholderTooSmall_ThrowsOverflowWithGuidance()
    {
        byte[] pdf = await RenderBasePdfAsync();
        (byte[] pfx, X509Certificate2 cert, RSA rsa) = CreateSelfSignedPfx("Small Placeholder");
        using (cert) using (rsa)
        {
            PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(async () =>
                await PdfSigner.SignAsync(pdf, new PdfSignatureOptions
                {
                    CertificatePfxBytes = pfx,
                    CertificatePassword = PfxPassword,
                    ContentsPlaceholderBytes = 1024
                }));
            Assert.Equal("SIG-OVERFLOW", ex.RuleId);
        }
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────

    private sealed class SimulatedHsm : IExternalSignature
    {
        private readonly RSA _rsa;
        internal SimulatedHsm(X509Certificate2 cert, RSA rsa)
        {
            CertificateChainDer = [cert.RawData];
            _rsa = rsa;
        }
        public IReadOnlyList<byte[]> CertificateChainDer { get; }
        public Task<byte[]> SignAsync(ReadOnlyMemory<byte> dataToSign,
            PdfSignatureHashAlgorithm hashAlgorithm, PdfRsaSignaturePadding rsaPadding,
            CancellationToken cancellationToken = default)
        {
            HashAlgorithmName hash = hashAlgorithm switch
            {
                PdfSignatureHashAlgorithm.Sha384 => HashAlgorithmName.SHA384,
                PdfSignatureHashAlgorithm.Sha512 => HashAlgorithmName.SHA512,
                _ => HashAlgorithmName.SHA256
            };
            return Task.FromResult(_rsa.SignData(dataToSign.Span, hash,
                rsaPadding == PdfRsaSignaturePadding.Pss
                    ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1));
        }
    }

    private sealed class AsyncTestTsaProvider : IPdfAsyncTsaTokenProvider
    {
        private readonly X509Certificate2 _tsaCert;
        internal AsyncTestTsaProvider(X509Certificate2 tsaCert) => _tsaCert = tsaCert;
        public Task<byte[]> GetTimeStampTokenAsync(ReadOnlyMemory<byte> digest,
            PdfSignatureHashAlgorithm hashAlgorithm, CancellationToken cancellationToken = default) =>
            Task.FromResult(PdfTsaClient.BuildSelfSignedTestTimeStampToken(
                _tsaCert, digest.ToArray(), DateTimeOffset.UtcNow, hashAlgorithm));
    }

    private static (byte[] Pfx, List<X509Certificate2> Chain, List<RSA> Keys) CreateChainPfx()
    {
        var keys = new List<RSA>();
        X509Certificate2 root = CreateCa("CN=Root CA", null, keys);
        X509Certificate2 intermediate = CreateCa("CN=Intermediate CA", root, keys);
        RSA leafKey = RSA.Create(2048);
        keys.Add(leafKey);
        var leafReq = new CertificateRequest("CN=Leaf Signer", leafKey,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafReq.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature, critical: true));
        leafReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        X509Certificate2 leafPublic = leafReq.Create(intermediate,
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1),
            RandomNumberGenerator.GetBytes(8));
        X509Certificate2 leaf = leafPublic.CopyWithPrivateKey(leafKey);
        leafPublic.Dispose();

        var collection = new X509Certificate2Collection { leaf, intermediate, root };
        byte[] pfx = collection.Export(X509ContentType.Pfx, PfxPassword)!;
        return (pfx, [leaf, intermediate, root], keys);
    }

    private static X509Certificate2 CreateCa(string subject, X509Certificate2? issuer, List<RSA> keys)
    {
        RSA key = RSA.Create(2048);
        keys.Add(key);
        var req = new CertificateRequest(subject, key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));
        if (issuer is null)
            return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        // Clamp to issuer expiry: UtcNow+2y computed after the issuer was
        // created can exceed issuer.NotAfter by seconds and throw.
        DateTimeOffset notAfter = DateTimeOffset.UtcNow.AddYears(2);
        DateTimeOffset issuerEnd = new(issuer.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        if (notAfter > issuerEnd) notAfter = issuerEnd.AddMinutes(-1);
        X509Certificate2 publicCert = req.Create(issuer,
            DateTimeOffset.UtcNow.AddDays(-1), notAfter,
            RandomNumberGenerator.GetBytes(8));
        X509Certificate2 withKey = publicCert.CopyWithPrivateKey(key);
        publicCert.Dispose();
        return withKey;
    }

    private static (byte[] Pfx, X509Certificate2 Leaf, X509Certificate2 Intermediate,
        X509Certificate2 Root, List<RSA> Keys) CreateChainWithRevocationExtensions()
    {
        var keys = new List<RSA>();
        X509Certificate2 root = CreateCa("CN=Revocation Root CA", null, keys);
        X509Certificate2 intermediate = CreateCa("CN=Revocation Intermediate CA", root, keys);
        RSA leafKey = RSA.Create(2048);
        keys.Add(leafKey);
        var leafReq = new CertificateRequest("CN=Revocation Leaf", leafKey,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leafReq.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature, critical: true));
        leafReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        leafReq.CertificateExtensions.Add(BuildAiaExtension(
            ("1.3.6.1.5.5.7.48.1", "http://ocsp.example.test/"),
            ("1.3.6.1.5.5.7.48.2", "http://ca.example.test/intermediate.cer")));
        leafReq.CertificateExtensions.Add(BuildCdpExtension("http://crl.example.test/leaf.crl"));
        X509Certificate2 leafPublic = leafReq.Create(intermediate,
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1),
            RandomNumberGenerator.GetBytes(8));
        X509Certificate2 leaf = leafPublic.CopyWithPrivateKey(leafKey);
        leafPublic.Dispose();
        // PFX contains ONLY the leaf: chain must be completed online.
        byte[] pfx = leaf.Export(X509ContentType.Pfx, PfxPassword);
        return (pfx, leaf, intermediate, root, keys);
    }

    private static X509Extension BuildAiaExtension(params (string Oid, string Uri)[] entries)
    {
        var w = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            foreach ((string oid, string uri) in entries)
            {
                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier(oid);
                    // GeneralName uniformResourceIdentifier [6] IA5String (implicit).
                    w.WriteCharacterString(
                        System.Formats.Asn1.UniversalTagNumber.IA5String, uri,
                        new System.Formats.Asn1.Asn1Tag(
                            System.Formats.Asn1.TagClass.ContextSpecific, 6));
                }
            }
        }
        return new X509Extension("1.3.6.1.5.5.7.1.1", w.Encode(), critical: false);
    }

    private static X509Extension BuildCdpExtension(string uri)
    {
        var w = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
        using (w.PushSequence()) // CRLDistributionPoints
        {
            using (w.PushSequence()) // DistributionPoint
            {
                using (w.PushSequence(new System.Formats.Asn1.Asn1Tag(
                           System.Formats.Asn1.TagClass.ContextSpecific, 0, isConstructed: true)))
                {
                    using (w.PushSequence(new System.Formats.Asn1.Asn1Tag(
                               System.Formats.Asn1.TagClass.ContextSpecific, 0, isConstructed: true)))
                    {
                        w.WriteCharacterString(
                            System.Formats.Asn1.UniversalTagNumber.IA5String, uri,
                            new System.Formats.Asn1.Asn1Tag(
                                System.Formats.Asn1.TagClass.ContextSpecific, 6));
                    }
                }
            }
        }
        return new X509Extension("2.5.29.31", w.Encode(), critical: false);
    }

    private static byte[] BuildFakeOcspResponse()
    {
        // OCSPResponse ::= SEQUENCE { responseStatus ENUMERATED successful(0) }
        // SEQUENCE { ENUMERATED 0 }
        return [0x30, 0x03, 0x0A, 0x01, 0x00];
    }

    private static byte[] BuildFakeCrl()
    {
        var w = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            using (w.PushSequence()) { w.WriteInteger(1); }
        }
        return w.Encode();
    }

    private sealed class FakeRevocationHandler : HttpMessageHandler
    {
        private readonly byte[] _ocsp;
        private readonly byte[] _crl;
        private readonly byte[] _issuerDer;
        internal bool OcspRequested { get; private set; }
        internal bool CrlRequested { get; private set; }
        internal bool IssuerRequested { get; private set; }

        internal FakeRevocationHandler(byte[] ocsp, byte[] crl, byte[] issuerDer)
        {
            _ocsp = ocsp;
            _crl = crl;
            _issuerDer = issuerDer;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string host = request.RequestUri?.Host ?? string.Empty;
            byte[] body;
            if (host.StartsWith("ocsp.", StringComparison.Ordinal))
            {
                OcspRequested = true;
                body = _ocsp;
            }
            else if (host.StartsWith("crl.", StringComparison.Ordinal))
            {
                CrlRequested = true;
                body = _crl;
            }
            else
            {
                IssuerRequested = true;
                body = _issuerDer;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            });
        }
    }
}
