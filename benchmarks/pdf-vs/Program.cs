using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using iText.Html2pdf;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Utils;
using iText.Signatures;
using Muonroi.Pdf;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Manipulation;
using Muonroi.Pdf.Ocr;
using Muonroi.Pdf.Ocr.Tesseract;
using Muonroi.Pdf.Rasterizer;
using PuppeteerSharp;
using PuppeteerSharp.Media;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.X509;

QuestPDF.Settings.License = LicenseType.Community;
Directory.CreateDirectory("out");

string Rows(int n) => string.Concat(Enumerable.Range(1, n).Select(i =>
    $"<tr><td>{i}</td><td>Sản phẩm số {i} — mô tả dài để kiểm tra xuống dòng trong ô bảng khi nội dung vượt quá chiều rộng cột</td><td style='text-align:right'>{(i * 12345):N0} ₫</td></tr>"));
string invoice = $"<html><head><style>body{{font-family:sans-serif}}table{{width:100%;border-collapse:collapse}}td,th{{border:1px solid #999;padding:4px}}</style></head><body><h1>HÓA ĐƠN GIÁ TRỊ GIA TĂNG</h1><p>Người mua: Nguyễn Văn Đức — Hà Nội</p><table><tr><th>STT</th><th>Mặt hàng</th><th>Thành tiền</th></tr>{Rows(8)}</table><p><b>Tổng cộng: 1.234.567 ₫</b></p></body></html>";
string table1000 = $"<html><head><style>table{{width:100%;border-collapse:collapse}}thead{{display:table-header-group}}td,th{{border:1px solid #ccc;padding:2px;font-size:10px}}</style></head><body><h1>Báo cáo 1000 dòng</h1><table><thead><tr><th>STT</th><th>Mô tả</th><th>Tiền</th></tr></thead><tbody>{Rows(1000)}</tbody></table></body></html>";
File.WriteAllText("out/invoice.html", invoice);
File.WriteAllText("out/table1000.html", table1000);

static (int Pages, string Text) Inspect(byte[] pdf, string? pw = null)
{
    var props = new ReaderProperties();
    if (pw != null) props.SetPassword(Encoding.UTF8.GetBytes(pw));
    using var reader = new PdfReader(new MemoryStream(pdf), props);
    using var doc = new PdfDocument(reader);
    var sb = new StringBuilder();
    for (int i = 1; i <= doc.GetNumberOfPages(); i++)
        sb.Append(PdfTextExtractor.GetTextFromPage(doc.GetPage(i)));
    return (doc.GetNumberOfPages(), sb.ToString());
}

async Task<byte[]?> Bench(string engine, string name, string expect, int reps, Func<Task<byte[]>> f, string? pw = null)
{
    try
    {
        byte[] pdf = await f(); // warmup
        var times = new List<double>(); var allocs = new List<double>();
        for (int i = 0; i < reps; i++)
        {
            GC.Collect(); long a0 = GC.GetTotalAllocatedBytes(true);
            var sw = Stopwatch.StartNew(); pdf = await f(); sw.Stop();
            times.Add(sw.Elapsed.TotalMilliseconds);
            allocs.Add((GC.GetTotalAllocatedBytes(true) - a0) / 1048576.0);
        }
        times.Sort(); allocs.Sort();
        await File.WriteAllBytesAsync($"out/{engine}-{name}.pdf", pdf);
        var (pages, text) = Inspect(pdf, pw);
        bool ok = expect.Length == 0 || text.Contains(expect, StringComparison.Ordinal);
        Console.WriteLine($"RESULT {engine,-10} {name,-28} ok={ok} pages={pages} bytes={pdf.Length} medianMs={times[times.Count/2]:F1} minMs={times[0]:F1} allocMB={allocs[allocs.Count/2]:F2}");
        return pdf;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"RESULT {engine,-10} {name,-28} ERROR {ex.GetType().Name}: {ex.Message.Split('\n')[0][..Math.Min(140, ex.Message.Split('\n')[0].Length)]}");
        return null;
    }
}

var muonroi = MPdf.Create(c => c.Policy.AllowModernLayout = true);
IBrowser? browser = null;
try
{
    browser = await Puppeteer.LaunchAsync(new LaunchOptions { Headless = true,
        ExecutablePath = Environment.GetEnvironmentVariable("CHROME_PATH") ?? "/usr/bin/chromium",
        Args = ["--no-sandbox","--disable-dev-shm-usage","--disable-gpu","--no-first-run"] });
    Console.WriteLine("Chromium launched");
} catch (Exception ex) { Console.WriteLine($"Chromium unavailable: {ex.Message}"); }

byte[]? mInv = null;
foreach (var (name, html, expect, reps) in new[]{("01-invoice-vn",invoice,"HÓA ĐƠN",5),("02-table-1000-rows",table1000,"Sản phẩm số 1000",3)})
{
    var r = await Bench("Muonroi", name, expect, reps, async () => (await muonroi.RenderToBytesAsync(html, new PdfRenderOptions())).Bytes);
    if (name.StartsWith("01")) mInv = r;
    await Bench("iText", name, expect, reps, () => { using var ms = new MemoryStream(); HtmlConverter.ConvertToPdf(html, ms); return Task.FromResult(ms.ToArray()); });
    if (browser != null) await Bench("Chromium", name, expect, reps, async () => {
        await using var page = await browser.NewPageAsync();
        await page.SetContentAsync(html, new NavigationOptions { WaitUntil = [WaitUntilNavigation.DOMContentLoaded], Timeout = 15000 });
        return await page.PdfDataAsync(new PdfOptions { Format = PaperFormat.A4, PrintBackground = true }); });
}
if (browser != null) await browser.CloseAsync();

await Bench("QuestPDF", "01-invoice-vn-code", "HÓA ĐƠN", 5, () => Task.FromResult(
    Document.Create(c => c.Page(p => { p.Size(PageSizes.A4); p.Margin(2, Unit.Centimetre);
        p.Content().Column(col => { col.Item().Text("HÓA ĐƠN GIÁ TRỊ GIA TĂNG").FontSize(18).Bold();
            col.Item().Table(t => { t.ColumnsDefinition(d => { d.ConstantColumn(40); d.RelativeColumn(); d.ConstantColumn(110); });
                for (int i = 1; i <= 8; i++) { t.Cell().Text(i.ToString());
                    t.Cell().Text($"Sản phẩm số {i} — mô tả dài để kiểm tra xuống dòng trong ô bảng");
                    t.Cell().AlignRight().Text($"{i*12345:N0} ₫"); } }); }); })).GeneratePdf()));
await Bench("QuestPDF", "02-table-1000-code", "Sản phẩm số 1000", 3, () => Task.FromResult(
    Document.Create(c => c.Page(p => { p.Size(PageSizes.A4); p.Margin(1, Unit.Centimetre);
        p.Header().Text("Báo cáo 1000 dòng");
        p.Content().Table(t => { t.ColumnsDefinition(d => { d.ConstantColumn(40); d.RelativeColumn(); d.ConstantColumn(110); });
            t.Header(h => { h.Cell().Text("STT"); h.Cell().Text("Mô tả"); h.Cell().Text("Tiền"); });
            for (int i = 1; i <= 1000; i++) { t.Cell().Text(i.ToString());
                t.Cell().Text($"Sản phẩm số {i} — mô tả dài để kiểm tra xuống dòng trong ô bảng khi nội dung vượt quá chiều rộng cột");
                t.Cell().AlignRight().Text($"{i*12345:N0} ₫"); } }); })).GeneratePdf()));

// ---- signing existing PDF (Muonroi invoice as input, self-signed RSA-2048) ----
using var rsa = RSA.Create(2048);
var req = new CertificateRequest("CN=Nguyễn Văn Định", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
byte[] pfx = cert.Export(X509ContentType.Pfx, "bench-pw");
var sigOpts = new PdfSignatureOptions { CertificatePfxBytes = pfx, CertificatePassword = "bench-pw",
    Reason = "Phê duyệt hóa đơn", Location = "Hà Nội, VN",
    Appearance = new PdfSignatureAppearance { X = 320, Y = 640, Width = 230, Height = 70,
        Preset = PdfSignatureAppearancePreset.Vietnamese } };
byte[]? mSigned = await Bench("Muonroi", "03-sign-existing", "HÓA ĐƠN", 5,
    () => Muonroi.Pdf.PdfSigner.SignAsync(mInv!, sigOpts));
if (mSigned != null) { var v = Muonroi.Pdf.PdfSigner.Verify(mSigned);
    Console.WriteLine($"VERIFY Muonroi signed: sigs={v.Signatures.Count} allIntegrityValid={v.AllIntegrityValid}"); }

await Bench("iText", "03-sign-existing", "HÓA ĐƠN", 5, () =>
{
    var factory = iText.Bouncycastleconnector.BouncyCastleFactoryCreator.GetFactory();
    var bcCert = new Org.BouncyCastle.X509.X509CertificateParser().ReadCertificate(cert.RawData);
    var chain = new iText.Commons.Bouncycastle.Cert.IX509Certificate[] { factory.CreateX509Certificate(bcCert) };
    using var outMs = new MemoryStream();
    var signer = new iText.Signatures.PdfSigner(new PdfReader(new MemoryStream(mInv!)), outMs, new StampingProperties());
    signer.SetFieldName("Signature1");
    signer.GetSignatureAppearance().SetReason("Phê duyệt hóa đơn").SetLocation("Hà Nội, VN")
        .SetPageRect(new iText.Kernel.Geom.Rectangle(320, 130, 230, 70)).SetPageNumber(1);
    signer.SignDetached(new RsaExternalSignature(rsa), chain, null, null, null, 0, iText.Signatures.PdfSigner.CryptoStandard.CADES);
    return Task.FromResult(outMs.ToArray());
});

// ---- merge 10x invoice ----
var ten = Enumerable.Repeat(mInv!, 10).ToList();
await Bench("Muonroi", "04-merge-10-invoices", "HÓA ĐƠN", 5, () => PdfManipulator.MergeAsync(ten));
await Bench("iText", "04-merge-10-invoices", "HÓA ĐƠN", 5, () =>
{
    using var outMs = new MemoryStream();
    using var doc = new PdfDocument(new PdfWriter(outMs));
    var merger = new PdfMerger(doc);
    foreach (var p in ten) { using var src = new PdfDocument(new PdfReader(new MemoryStream(p))); merger.Merge(src, 1, src.GetNumberOfPages()); }
    doc.Close(); return Task.FromResult(outMs.ToArray());
});

// ---- decrypt AES-256 (Muonroi-written, user pw) -> plain ----
byte[] locked = (await muonroi.RenderToBytesAsync(invoice, new PdfRenderOptions {
    Encryption = new PdfEncryptionOptions { Algorithm = PdfEncryptionAlgorithm.Aes256,
        UserPassword = "open-sesame", OwnerPassword = "master-key" } })).Bytes;
await File.WriteAllBytesAsync("out/Muonroi-05-encrypted-aes256.pdf", locked);
Console.WriteLine($"INFO encrypted bytes={locked.Length} inspectNoPwEncrypted={PdfManipulator.Inspect(locked).IsEncrypted}");
await Bench("Muonroi", "05-decrypt-aes256", "HÓA ĐƠN", 5,
    () => PdfManipulator.MergeAsync([locked], new PdfOpenOptions { Password = "open-sesame" }));
await Bench("iText", "05-decrypt-aes256", "HÓA ĐƠN", 5, () =>
{
    using var outMs = new MemoryStream();
    using var src = new PdfDocument(new PdfReader(new MemoryStream(locked),
        new ReaderProperties().SetPassword(Encoding.UTF8.GetBytes("open-sesame"))));
    using var dst = new PdfDocument(new PdfWriter(outMs));
    src.CopyPagesTo(1, src.GetNumberOfPages(), dst); dst.Close();
    return Task.FromResult(outMs.ToArray());
});

// ---- rasterize invoice @150dpi ----
var rasterizer = new PdfRasterizer();
await Bench("Muonroi", "06-rasterize-150dpi-png", "", 5, async () =>
    (await rasterizer.RasterizePageAsync(mInv!, 0, new PdfRasterizeOptions { Dpi = 150 })).ToPng());

// ---- OCR searchable: scanned (image-only @200dpi) -> Tesseract vie+eng ----
var page200 = await rasterizer.RasterizePageAsync(mInv!, 0, new PdfRasterizeOptions { Dpi = 200 });
var emptySvc = new PdfOcrService(rasterizer, new EmptyEngine());
byte[] scanned = await emptySvc.CreateSearchablePdfFromImagesAsync([(page200.ToPng(), 200)], new PdfOcrOptions { Dpi = 200 });
await File.WriteAllBytesAsync("out/Muonroi-07-scanned-imageonly.pdf", scanned);
var ocrSvc = new PdfOcrService(rasterizer, new TesseractOcrEngine());
var ocrOpts = new PdfOcrOptions { Dpi = 200 };
byte[]? searchable = await Bench("Muonroi", "07-ocr-searchable-200dpi", "", 3,
    () => ocrSvc.CreateSearchablePdfAsync(scanned, ocrOpts));
if (searchable != null)
{
    var txt = await PdfManipulator.ExtractTextAsync(searchable);
    Console.WriteLine($"OCR searchable text sample: {txt[0][..Math.Min(220, txt[0].Length)].Replace("\n"," | ")}");
    var pages = await ocrSvc.OcrPdfAsync(scanned, ocrOpts);
    var words = pages[0].Result.Words;
    string[] expectTokens = ["HÓA","ĐƠN","GIÁ","TRỊ","GIA","TĂNG","Người","mua","Nguyễn","Văn","Đức","Hà","Nội","Tổng","cộng"];
    string all = string.Join(" ", words.Select(w => w.Text));
    int hit = expectTokens.Count(t => all.Contains(t, StringComparison.OrdinalIgnoreCase));
    Console.WriteLine($"OCR words={words.Count} meanConf={pages[0].Result.MeanConfidence:F1} tokenRecall={hit}/{expectTokens.Length}={100.0*hit/expectTokens.Length:F1}%");
}
Console.WriteLine($"RSS MB: {Process.GetCurrentProcess().WorkingSet64/1048576}");

sealed class EmptyEngine : IPdfOcrEngine
{
    public Task<PdfOcrResult> RecognizeAsync(PdfOcrImage image, PdfOcrOptions options, CancellationToken ct = default)
        => Task.FromResult(new PdfOcrResult([]));
}
sealed class RsaExternalSignature(RSA rsa) : IExternalSignature
{
    public string GetDigestAlgorithmName() => "SHA256";
    public string GetSignatureAlgorithmName() => "RSA";
    public iText.Commons.Bouncycastle.Asn1.IAsn1Encodable GetSignatureMechanismParameters() => null!;
    public byte[] Sign(byte[] message) => rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
}
