// Compile-verified Muonroi.Pdf snippets used by
//   ../migrate-from-dinktopdf.md  and  ../migrate-from-itext.md
// Every Muonroi code block in those guides appears here (the guides may trim
// surrounding scaffolding). Run: dotnet run -- [output-dir]
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Pdf;                       // PdfSigner
using Muonroi.Pdf.Abstractions;          // IMPdfService, PdfRenderOptions, ...
using Muonroi.Pdf.Abstractions.Manipulation; // PdfPageRange, PdfRect, ...
using Muonroi.Pdf.Extensions;            // AddPdf
using Muonroi.Pdf.Manipulation;          // PdfManipulator, PdfOpenOptions

string outDir = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
Directory.CreateDirectory(outDir);

// ── DI registration (replaces SynchronizedConverter / IConverter singleton,
//    and iText's static HtmlConverter calls) ────────────────────────────────
var services = new ServiceCollection();
services.AddPdf(cfg =>
{
    // Opt in to real flexbox/grid rendering (LegacyPrintPolicy gate).
    cfg.Policy.AllowModernLayout = true;
    // Register your own TTF/OTF instead of relying on OS-installed fonts:
    // cfg.FontResolver.Fonts.Add(new PdfFontEntry
    // {
    //     Family = "Be Vietnam Pro", Path = "fonts/BeVietnamPro-Regular.ttf", Weight = 400
    // });
});
using ServiceProvider provider = services.BuildServiceProvider();
IMPdfService pdf = provider.GetRequiredService<IMPdfService>();

const string html = """
    <html><head><style>
      body { font-family: Arial, sans-serif; font-size: 12pt; }
      h1 { color: #0c6b6b; }
      table { border-collapse: collapse; width: 100%; }
      td, th { border: 1px solid #999; padding: 4px 8px; }
    </style></head><body>
      <h1>Hóa đơn GTGT — INV-2026-001</h1>
      <table><tr><th>Mặt hàng</th><th>Thành tiền</th></tr>
      <tr><td>Dịch vụ tư vấn</td><td>1.250.000 ₫</td></tr></table>
    </body></html>
    """;

// ── DinkToPdf GlobalSettings/ObjectSettings -> PdfRenderOptions ────────────
var options = new PdfRenderOptions
{
    PageSize = PdfPageSize.A4,                    // GlobalSettings.PaperSize
    Orientation = PdfOrientation.Portrait,        // GlobalSettings.Orientation
    Margins = new PdfMargins(15, 15, 15, 15),     // GlobalSettings.Margins (mm)
    Zoom = 0.8f,                                  // reproduce wkhtmltopdf scaling
    ShrinkToFit = true,                           // WebSettings.EnableIntelligentShrinking
    Header = new PdfHeaderFooter(CenterHtml: "<span>Công ty ABC</span>", HeightMm: 10, ShowLine: true)
    {
        SpacingMm = 4                             // HeaderSettings.Spacing
    },
    Footer = new PdfHeaderFooter(
        LeftHtml: "<span>INV-2026-001</span>",
        // CSS counters replace wkhtmltopdf [page]/[topage] tokens:
        RightHtml: "<span>Trang <span class='p'></span></span><style>.p::after{content:counter(page) ' / ' counter(pages);}</style>",
        HeightMm: 10),
    UserStyleSheet = "h1 { letter-spacing: 0.5px; }", // ObjectSettings.WebSettings.UserStyleSheet (inline CSS)
    Metadata = new PdfDocumentMetadata            // GlobalSettings.DocumentTitle + iText DocumentInfo
    {
        Title = "Hóa đơn INV-2026-001",
        Author = "Công ty ABC",
        Language = "vi-VN"
    },
    TemplateId = "invoice-v1",
    EnablePrintDiagnostics = true
};

// Stream overload (recommended): no full-document buffering.
await using (FileStream fs = File.Create(Path.Combine(outDir, "invoice.pdf")))
{
    PdfRenderResult meta = await pdf.RenderAsync(html, fs, options);
    Console.WriteLine($"render: {meta.PageCount} page(s), {meta.ByteCount} bytes, policy={meta.PolicyId}");
}

// Byte[] convenience overload (DinkToPdf converter.Convert(doc) equivalent).
(byte[] bytes, PdfRenderResult metadata) = await pdf.RenderToBytesAsync(html, options);
Console.WriteLine($"bytes: {bytes.Length}, pages={metadata.PageCount}");

// Multiple HTML fragments, each starting on a new page
// (replaces multiple ObjectSettings / iText convertToElements appends).
await using (var ms = new MemoryStream())
{
    PdfRenderResult multi = await pdf.RenderMultiPageAsync(
        new[] { html, "<html><body><h1>Phụ lục</h1></body></html>" }, ms, options);
    Console.WriteLine($"multi: {multi.PageCount} page(s)");
}

// Sample-only credentials generated at runtime (never hardcode secrets).
string sampleUserPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
string sampleOwnerPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
string samplePfxPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));

// ── iText-style extras: encryption, PDF/A-3 + Factur-X, watermark ──────────
var secured = options with
{
    Encryption = new PdfEncryptionOptions
    {
        Algorithm = PdfEncryptionAlgorithm.Aes256,
        UserPassword = sampleUserPassword,
        OwnerPassword = sampleOwnerPassword,
        Permissions = PdfPermissions.Print | PdfPermissions.PrintHighQuality
    },
    Watermark = new PdfWatermark("BẢN NHÁP")
};
(byte[] encrypted, _) = await pdf.RenderToBytesAsync(html, secured);

var archival = options with
{
    Conformance = PdfAConformance.PdfA3b,
    // Caller supplies a real EN 16931 CII document; only well-formedness is checked here.
    FacturX = new PdfFacturXOptions
    {
        Xml = Encoding.UTF8.GetBytes(
            "<rsm:CrossIndustryInvoice xmlns:rsm=\"urn:un:unece:uncefact:data:standard:CrossIndustryInvoice:100\"/>")
    }
};
(byte[] facturX, _) = await pdf.RenderToBytesAsync(html, archival);
Console.WriteLine($"encrypted={encrypted.Length}B facturX={facturX.Length}B");

// ── Existing-PDF manipulation (iText PdfReader/PdfWriter/PdfMerger) ────────
PdfDocumentInfo info = PdfManipulator.Inspect(bytes);
Console.WriteLine($"inspect: {info.PageCount} page(s), encrypted={info.IsEncrypted}, title={info.Title}");

byte[] merged = await PdfManipulator.MergeAsync(new[] { bytes, facturX });
IReadOnlyList<byte[]> split = await PdfManipulator.SplitAsync(
    merged, new[] { PdfPageRange.Single(1), new PdfPageRange(2, 2) });
byte[] firstPage = await PdfManipulator.ExtractPagesAsync(merged, new[] { 0 }); // 0-based
IReadOnlyList<string> texts = await PdfManipulator.ExtractTextAsync(bytes);
Console.WriteLine($"merged={merged.Length}B split={split.Count} first={firstPage.Length}B text[0]={texts[0][..Math.Min(40, texts[0].Length)]}...");

// Password-protected input (decrypt on open; output is unencrypted):
byte[] decrypted = await PdfManipulator.ExtractPagesAsync(
    encrypted, new[] { 0 }, new PdfOpenOptions { Password = sampleUserPassword });
Console.WriteLine($"decrypted extract: {decrypted.Length}B");

// Redaction + stamp/overlay:
byte[] redacted = await PdfManipulator.RedactAsync(bytes,
    new[] { new PdfRedactionRegion(0, new PdfRect(40, 40, 220, 30)) },
    new PdfRedactOptions { ScrubMetadata = true });
byte[] stamped = await PdfManipulator.OverlayAsync(bytes, firstPage,
    new PdfOverlayOptions { TargetPageIndexes = new[] { 0 }, Scale = 0.5 });
Console.WriteLine($"redacted={redacted.Length}B stamped={stamped.Length}B");

// ── Signing an existing PDF (iText PdfSigner + StampingProperties) ─────────
// Self-signed cert only so this sample runs standalone; in production load
// your CA-issued PFX (e.g. VN CA / HSM-backed) from a secret store.
using RSA rsa = RSA.Create(2048);
var req = new CertificateRequest("CN=Công ty ABC, O=Công ty ABC, C=VN", rsa,
    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
using X509Certificate2 cert = req.CreateSelfSigned(
    DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
byte[] pfx = cert.Export(X509ContentType.Pfx, samplePfxPassword);

var signOptions = new PdfSignatureOptions
{
    CertificatePfxBytes = pfx,
    CertificatePassword = samplePfxPassword,
    FieldName = "Signature1",
    Reason = "Ký hóa đơn điện tử",
    Location = "TP. Hồ Chí Minh, VN",
    // Vietnamese CA-style stamp: red text, green tick, no card border.
    Appearance = PdfSignatureAppearance.Vietnamese(pageIndex: 0, x: 340, y: 700, width: 230, height: 64)
};
byte[] signed = await PdfSigner.SignAsync(bytes, signOptions);
await File.WriteAllBytesAsync(Path.Combine(outDir, "invoice-signed.pdf"), signed);

// Sequential second signature (incremental update, first stays valid):
byte[] doubleSigned = await PdfSigner.SignAsync(signed, signOptions with
{
    FieldName = "Signature2",
    Appearance = new PdfSignatureAppearance
    {
        PageIndex = 0, X = 340, Y = 620, Width = 230, Height = 64,
        TextLines = new[]
        {
            new PdfSignatureTextLine { Text = "Ký bởi: Công ty ABC", Color = "#c00000", Bold = true },
            new PdfSignatureTextLine { Text = "Ngày ký: 29/12/2026", Color = "#c00000" }
        }
    }
});

// Verify (iText SignatureUtil equivalent):
PdfSignatureVerificationResult verification = PdfSigner.Verify(doubleSigned);
foreach (PdfSignatureInfo sig in verification.Signatures)
    Console.WriteLine($"sig {sig.FieldName}: valid={sig.SignatureValid} digest={sig.DocumentDigestValid} " +
                      $"coversWhole={sig.CoversWholeDocument} chain={sig.ChainStatus}");

// Sign during render instead of as a second pass:
(byte[] renderSigned, _) = await pdf.RenderToBytesAsync(html, options with { Signature = signOptions });
Console.WriteLine($"render+signed: {renderSigned.Length}B");

// ── External / HSM signing (compile-checked; not executed here) ────────────
static async Task<byte[]> SignWithHsmAsync(byte[] pdfBytes, IExternalSignature hsm, CancellationToken ct)
{
    // One-shot: library builds CMS signed attributes, provider signs them.
    return await PdfSigner.SignAsync(pdfBytes, new PdfSignatureOptions
    {
        ExternalSignature = hsm,
        Appearance = PdfSignatureAppearance.Vietnamese()
    }, ct);
}

static async Task<byte[]> SignDeferredAsync(
    byte[] pdfBytes, IReadOnlyList<byte[]> chainDer,
    Func<byte[], CancellationToken, Task<byte[]>> signDigest, CancellationToken ct)
{
    // Two-phase: prepare -> send DigestToSign to cloud CA -> complete.
    PdfPreparedSignature prepared = await PdfSigner.PrepareExternalSignatureAsync(
        pdfBytes,
        new PdfSignatureOptions { ExternalCertificateChainDer = chainDer },
        ct);
    byte[] signatureValue = await signDigest(prepared.DigestToSign, ct);
    return await PdfSigner.CompleteExternalSignatureAsync(prepared, signatureValue, timestamp: null, ct);
}

// Referenced so the compiler keeps the helpers above.
_ = (Func<byte[], IExternalSignature, CancellationToken, Task<byte[]>>)SignWithHsmAsync;
_ = (Func<byte[], IReadOnlyList<byte[]>, Func<byte[], CancellationToken, Task<byte[]>>, CancellationToken, Task<byte[]>>)SignDeferredAsync;

Console.WriteLine("OK");
