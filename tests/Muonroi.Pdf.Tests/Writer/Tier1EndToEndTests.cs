using System.Formats.Asn1;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Fonts.Liberation;
using Muonroi.Pdf.Internal.Writer;

namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// End-to-end rendering verification for all 5 Tier-1 Enterprise PDF capabilities:
/// PDF/UA-1 Tagged PDF, AES-256 (V=5 R=6), PAdES-T/LT + Visible Stamp, Streaming + /ObjStm,
/// CSS box-shadow + z-index, and optional Muonroi.Pdf.Fonts.Liberation package.
/// </summary>
public sealed class Tier1EndToEndTests
{
    [Fact]
    public async Task Aes256_EndToEnd_EmitsPdf20AndDecryptsPageStreamWithUserPassword()
    {
        var encOpts = new PdfEncryptionOptions
        {
            Algorithm = PdfEncryptionAlgorithm.Aes256,
            UserPassword = "user-256-pass",
            OwnerPassword = "owner-256-pass",
            Permissions = PdfPermissions.Print | PdfPermissions.CopyContents
        };

        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(
            "<html><body><h1>AES-256 Confidential</h1><p>ISO 32000-2 V=5 R=6.</p></body></html>",
            new PdfRenderOptions { Encryption = encOpts });

        Assert.Equal(1, meta.PageCount);
        string latin1 = Encoding.Latin1.GetString(pdf);
        Assert.StartsWith("%PDF-2.0\n", latin1, StringComparison.Ordinal);
        Assert.Contains("/Filter /Standard /V 5 /R 6 /Length 256", latin1, StringComparison.Ordinal);
        Assert.Contains("/CFM /AESV3", latin1, StringComparison.Ordinal);
        Assert.Contains("/OE <", latin1, StringComparison.Ordinal);
        Assert.Contains("/UE <", latin1, StringComparison.Ordinal);
        Assert.Contains("/Perms <", latin1, StringComparison.Ordinal);

        // Extract object 4 (Page 0 content stream) and decrypt with AES-256 FEK
        byte[] encryptedStream = ExtractObjectStream(pdf, objectId: 4);
        byte[] u48 = Convert.FromHexString(Regex.Match(latin1, @"/U <([0-9A-Fa-f]+)>").Groups[1].Value);
        byte[] ue32 = Convert.FromHexString(Regex.Match(latin1, @"/UE <([0-9A-Fa-f]+)>").Groups[1].Value);
        byte[] fileKey = PdfAes256Encryptor.RecoverFileKeyWithUserPassword("user-256-pass", u48, ue32);
        var decryptor = PdfAes256Encryptor.FromFileKey(fileKey);
        byte[] decryptedCompressed = decryptor.DecryptData(encryptedStream, objectId: 4);
        string contentOps = Encoding.ASCII.GetString(InflateZlib(decryptedCompressed));
        Assert.Contains("BT", contentOps, StringComparison.Ordinal);
        Assert.Contains("Tj", contentOps, StringComparison.Ordinal);
        Assert.Contains("ET", contentOps, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PadesTltVisibleSignature_EndToEnd_EmitsAppearanceDssAndRfc3161Timestamp()
    {
        using RSA signerRsa = RSA.Create(2048);
        var signerReq = new CertificateRequest("CN=Nguyen Van A, O=Muonroi Corp", signerRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 signerCert = signerReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        byte[] pfxBytes = signerCert.Export(X509ContentType.Pfx, "sig-pass");

        using RSA tsaRsa = RSA.Create(2048);
        var tsaReq = new CertificateRequest("CN=Muonroi Test TSA", tsaRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 tsaCert = tsaReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        var tsaProvider = new TestOfflineTsaProvider(tsaCert);
        byte[] fakeOcsp = [0x30, 0x03, 0x0A, 0x01, 0x00];
        byte[] fakeCrl = [0x30, 0x04, 0x02, 0x02, 0x01, 0x02];

        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><h1>Hợp đồng dịch vụ</h1><p>Ký số chuẩn PAdES-LT kèm con dấu hiển thị.</p></body></html>",
            new PdfRenderOptions
            {
                Signature = new PdfSignatureOptions
                {
                    CertificatePfxBytes = pfxBytes,
                    CertificatePassword = "sig-pass",
                    FieldName = "DirectorSignature",
                    Reason = "Approved for payment",
                    Location = "Ho Chi Minh City",
                    UseCadesDetached = true,
                    Appearance = new PdfSignatureAppearance
                    {
                        PageIndex = 0,
                        X = 36f,
                        Y = 120f,
                        Width = 220f,
                        Height = 68f,
                        Title = "Digitally Signed"
                    },
                    Timestamp = new PdfTimestampOptions { CustomProvider = tsaProvider },
                    LtvValidationData = new PdfLtvValidationData
                    {
                        ExtraCertificates = [tsaCert.RawData],
                        OcspResponses = [fakeOcsp],
                        Crls = [fakeCrl]
                    }
                }
            });

        string ascii = Encoding.Latin1.GetString(pdf);
        // Visible signature appearance Form XObject + non-zero /Rect + /AP /N
        Assert.Contains("/AP << /N ", ascii, StringComparison.Ordinal);
        Assert.Contains("/Subtype /Form", ascii, StringComparison.Ordinal);
        Assert.DoesNotContain("/Rect [0 0 0 0]", ascii, StringComparison.Ordinal);

        // PAdES-LT Document Security Store
        Assert.Contains("/DSS ", ascii, StringComparison.Ordinal);
        Assert.Contains("/Type /DSS", ascii, StringComparison.Ordinal);
        Assert.Contains("/Certs [", ascii, StringComparison.Ordinal);
        Assert.Contains("/OCSPs [", ascii, StringComparison.Ordinal);
        Assert.Contains("/CRLs [", ascii, StringComparison.Ordinal);

        // Extract CMS and verify PAdES-T unsignedAttrs contains id-aa-signatureTimeStampToken
        Match brMatch = Regex.Match(ascii, @"/ByteRange \[(\d+) (\d+) (\d+) (\d+)\]");
        Assert.True(brMatch.Success);
        int l1 = int.Parse(brMatch.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        int o2 = int.Parse(brMatch.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        string hexContents = Encoding.ASCII.GetString(pdf, l1 + 1, (o2 - 1) - (l1 + 1));
        byte[] rawPadded = Convert.FromHexString(hexContents);
        byte[] exactDer = new AsnReader(rawPadded, AsnEncodingRules.DER).ReadEncodedValue().ToArray();
        string derAsciiOidProbe = BitConverter.ToString(exactDer);
        Assert.True(exactDer.Length > 500 && derAsciiOidProbe.Length > 0);
        Assert.True(HasUnsignedAttributeOid(exactDer, PdfDigitalSigner.OidSignatureTimeStampToken),
            "Expected PAdES-T id-aa-signatureTimeStampToken in CMS SignerInfo.unsignedAttrs.");
    }

    [Fact]
    public async Task TaggedPdfUa1AndPdfA2b_EndToEnd_EmitsStructTreeRootParentTreeAndMarkedContent()
    {
        string html = """
            <html><body>
              <h1>Accessible Report</h1>
              <p>Semantic paragraph text.</p>
              <table>
                <thead><tr><th>Item</th><th>Amount</th></tr></thead>
                <tbody><tr><td>Service</td><td>100</td></tr></tbody>
              </table>
              <svg width="40" height="20" aria-label="Company badge">
                <rect x="0" y="0" width="40" height="20" fill="#0c6b6b" />
              </svg>
            </body></html>
            """;

        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            html,
            new PdfRenderOptions
            {
                Conformance = PdfAConformance.PdfA2b,
                EnableTaggedPdf = true,
                Metadata = new PdfDocumentMetadata
                {
                    Title = "Accessible Invoice",
                    Language = "en-US"
                }
            });

        string latin1 = Encoding.Latin1.GetString(pdf);
        string utf8 = Encoding.UTF8.GetString(pdf);

        Assert.Contains("/MarkInfo << /Marked true >>", latin1, StringComparison.Ordinal);
        Assert.Contains("/StructTreeRoot ", latin1, StringComparison.Ordinal);
        Assert.Contains("/ViewerPreferences << /DisplayDocTitle true >>", latin1, StringComparison.Ordinal);
        Assert.Contains("/StructParents 0", latin1, StringComparison.Ordinal);
        Assert.Contains("/Type /StructTreeRoot", latin1, StringComparison.Ordinal);
        Assert.Contains("/S /Document", latin1, StringComparison.Ordinal);
        Assert.Contains("/S /H1", latin1, StringComparison.Ordinal);
        Assert.Contains("/S /P", latin1, StringComparison.Ordinal);
        Assert.Contains("/S /TH", latin1, StringComparison.Ordinal);
        Assert.Contains("/S /TD", latin1, StringComparison.Ordinal);
        Assert.Contains("/S /Figure", latin1, StringComparison.Ordinal);
        Assert.Contains("/Alt (Company badge)", latin1, StringComparison.Ordinal);
        Assert.Contains("<pdfaid:part>2</pdfaid:part>", utf8, StringComparison.Ordinal);
        Assert.Contains("<pdfuaid:part>1</pdfuaid:part>", utf8, StringComparison.Ordinal);

        string pageContent = Encoding.ASCII.GetString(InflateZlib(ExtractObjectStream(pdf, objectId: 4)));
        Assert.Contains("/H1 << /MCID ", pageContent, StringComparison.Ordinal);
        Assert.Contains("/Figure << /MCID ", pageContent, StringComparison.Ordinal);
        Assert.Contains("BDC", pageContent, StringComparison.Ordinal);
        Assert.Contains("EMC", pageContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamingAndCompressedObjectStreams_EndToEnd_ProduceValidPdfsAndObjStmIsSmaller()
    {
        var sb = new StringBuilder("<html><body><h1>Large Table</h1><table><thead><tr><th>#</th><th>Description</th></tr></thead><tbody>");
        for (int i = 1; i <= 40; i++)
            sb.Append($"<tr><td>{i}</td><td>Line item description #{i} with text</td></tr>");
        sb.Append("</tbody></table></body></html>");
        string html = sb.ToString();

        (byte[] buffered, PdfRenderResult bufMeta) = await MPdf.RenderToBytesAsync(
            html, new PdfRenderOptions { WriterMode = PdfWriterMode.Buffered });

        using var streamingMs = new MemoryStream();
        PdfRenderResult streamMeta = await MPdf.RenderAsync(
            html, streamingMs, new PdfRenderOptions { WriterMode = PdfWriterMode.Streaming });
        byte[] streamed = streamingMs.ToArray();

        (byte[] objStm, PdfRenderResult objStmMeta) = await MPdf.RenderToBytesAsync(
            html, new PdfRenderOptions { WriterMode = PdfWriterMode.CompressedObjectStreams });

        Assert.Equal(bufMeta.PageCount, streamMeta.PageCount);
        Assert.Equal(bufMeta.PageCount, objStmMeta.PageCount);
        Assert.StartsWith("%PDF-1.7\n", Encoding.Latin1.GetString(streamed), StringComparison.Ordinal);
        Assert.Contains("%%EOF", Encoding.Latin1.GetString(streamed), StringComparison.Ordinal);

        string objStmLatin1 = Encoding.Latin1.GetString(objStm);
        Assert.Contains("/Type /ObjStm", objStmLatin1, StringComparison.Ordinal);
        Assert.Contains("/Type /XRef", objStmLatin1, StringComparison.Ordinal);
        Assert.True(objStm.Length < buffered.Length,
            $"Expected /ObjStm PDF ({objStm.Length} B) to be smaller than classic buffered PDF ({buffered.Length} B).");
    }

    [Fact]
    public async Task BoxShadow_ZIndex_And_LiberationFontPackage_RenderCleanly()
    {
        string html = """
            <html><head><style>
              .card {
                width: 240px;
                padding: 12px;
                border-radius: 8px;
                background-color: #ffffff;
                box-shadow: 4px 6px 8px rgba(0, 0, 0, 0.3);
                z-index: 10;
              }
              .backdrop {
                width: 240px;
                height: 20px;
                background-color: #eeeeee;
                z-index: 1;
              }
            </style></head><body>
              <div class="card"><p>Elevated card</p></div>
              <div class="backdrop"></div>
            </body></html>
            """;

        var services = new ServiceCollection();
        services.AddPdf();
        services.AddLiberationFonts();
        using ServiceProvider sp = services.BuildServiceProvider();

        IFontResolver resolver = sp.GetRequiredService<IFontResolver>();
        Assert.IsType<LiberationFontResolver>(resolver);

        IMPdfService pdfService = sp.GetRequiredService<IMPdfService>();
        (byte[] pdf, PdfRenderResult meta) = await pdfService.RenderToBytesAsync(html, new PdfRenderOptions());

        Assert.Equal(1, meta.PageCount);
        string latin1 = Encoding.Latin1.GetString(pdf);
        Assert.Contains("/ExtGState <<", latin1, StringComparison.Ordinal);

        string contentOps = Encoding.ASCII.GetString(InflateZlib(ExtractObjectStream(pdf, objectId: 4)));
        // Box-shadow draws alpha-blended rounded paths (gs + cubic Bezier 'c' + fill 'f')
        Assert.Contains(" gs", contentOps, StringComparison.Ordinal);
        Assert.Contains(" c\n", contentOps, StringComparison.Ordinal);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private sealed class TestOfflineTsaProvider(X509Certificate2 tsaCert) : IPdfTsaTokenProvider
    {
        public byte[] GetTimeStampToken(byte[] signatureSha256Digest)
            => PdfTsaClient.BuildSelfSignedTestTimeStampToken(tsaCert, signatureSha256Digest, DateTimeOffset.UtcNow);
    }

    private static bool HasUnsignedAttributeOid(byte[] cmsDer, string expectedOid)
    {
        var r = new AsnReader(cmsDer, AsnEncodingRules.DER);
        AsnReader ci = r.ReadSequence();
        ci.ReadObjectIdentifier();
        AsnReader sd = ci.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadSequence();
        sd.ReadInteger();
        sd.ReadSetOf();
        sd.ReadSequence();
        if (sd.HasData && sd.PeekTag() == new Asn1Tag(TagClass.ContextSpecific, 0, true))
            sd.ReadEncodedValue();
        AsnReader signerInfo = sd.ReadSetOf().ReadSequence();
        signerInfo.ReadInteger();
        signerInfo.ReadSequence();
        signerInfo.ReadSequence();
        if (signerInfo.HasData && signerInfo.PeekTag() == new Asn1Tag(TagClass.ContextSpecific, 0, true))
            signerInfo.ReadEncodedValue();
        signerInfo.ReadSequence();
        signerInfo.ReadOctetString();
        if (!signerInfo.HasData) return false;

        AsnReader unsignedAttrs = signerInfo.ReadSetOf(new Asn1Tag(TagClass.ContextSpecific, 1, true));
        while (unsignedAttrs.HasData)
        {
            AsnReader attr = unsignedAttrs.ReadSequence();
            if (attr.ReadObjectIdentifier() == expectedOid)
                return true;
        }
        return false;
    }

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
}
