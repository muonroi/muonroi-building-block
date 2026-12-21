using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Muonroi.Pdf;
using Muonroi.Pdf.Abstractions;

string outputDir = args.Length > 0 && !string.IsNullOrWhiteSpace(args[0])
    ? args[0]
    : "./pdf-conformance-out";

Directory.CreateDirectory(outputDir);

var standardHtml = """
    <!DOCTYPE html>
    <html lang="vi">
    <head>
      <meta charset="utf-8" />
      <style>
        body { font-family: "Liberation Sans", sans-serif; font-size: 11pt; color: #1b2430; }
        .card { border: 1px solid #0c6b6b; border-radius: 8px; padding: 12px; background-color: rgba(12, 107, 107, 0.08); margin-bottom: 12px; }
        .badge { display: inline-block; padding: 4px 10px; border-radius: 6px; background-color: #0c6b6b; color: #ffffff; opacity: 0.85; font-size: 9pt; }
        table { width: 100%; border-collapse: collapse; margin-top: 10px; }
        th, td { border: 1px solid #cbd5e1; padding: 6px 8px; text-align: left; }
        th { background-color: #f1f5f9; }
      </style>
    </head>
    <body>
      <div class="card">
        <h1>Báo cáo kiểm chuẩn Muonroi.Pdf</h1>
        <p>Cộng hòa xã hội chủ nghĩa Việt Nam — Hóa đơn điện tử và tài liệu lưu trữ chuẩn quốc tế.</p>
        <span class="badge">PDF 1.7 Standard</span>
      </div>
      <svg width="160" height="44" viewBox="0 0 160 44" xmlns="http://www.w3.org/2000/svg">
        <rect x="2" y="2" width="156" height="40" rx="8" ry="8" fill="#0c6b6b" fill-opacity="0.18" stroke="#0c6b6b" stroke-width="2" />
        <circle cx="24" cy="22" r="10" fill="#0c6b6b" />
        <line x1="44" y1="22" x2="144" y2="22" stroke="#0c6b6b" stroke-width="2" />
      </svg>
      <table>
        <thead>
          <tr><th>Mã hàng</th><th>Tên sản phẩm</th><th>Số lượng</th><th>Thành tiền (VND)</th></tr>
        </thead>
        <tbody>
          <tr><td>SP-001</td><td>Giấy chứng nhận điện tử</td><td>2</td><td>1,200,000</td></tr>
          <tr><td>SP-002</td><td>Dịch vụ lưu trữ PDF/A-2b</td><td>1</td><td>2,500,000</td></tr>
        </tbody>
      </table>
    </body>
    </html>
    """;

var pdfA2bHtml = """
    <!DOCTYPE html>
    <html lang="vi">
    <head>
      <meta charset="utf-8" />
      <style>
        body { font-family: "Liberation Sans", sans-serif; font-size: 11pt; color: #111827; }
        h1 { font-size: 16pt; color: #0c6b6b; }
        table { width: 100%; border-collapse: collapse; margin-top: 10px; }
        th, td { border: 1px solid #94a3b8; padding: 6px 8px; text-align: left; }
        th { background-color: #e2e8f0; }
      </style>
    </head>
    <body>
      <h1>Hóa đơn lưu trữ chuẩn PDF/A-2b</h1>
      <p>Tài liệu tuân thủ ISO 19005-2 với siêu dữ liệu XMP, cấu hình màu sRGB OutputIntent và phông chữ nhúng đầy đủ.</p>
      <table>
        <thead>
          <tr><th>STT</th><th>Hạng mục</th><th>Giá trị</th></tr>
        </thead>
        <tbody>
          <tr><td>1</td><td>Tiêu chuẩn lưu trữ</td><td>ISO 19005-2 (PDF/A-2b)</td></tr>
          <tr><td>2</td><td>Bảng mã tiếng Việt</td><td>Unicode UTF-8 / Identity-H</td></tr>
        </tbody>
      </table>
    </body>
    </html>
    """;

var pdfUaHtml = """
    <!DOCTYPE html>
    <html lang="vi">
    <head>
      <meta charset="utf-8" />
      <style>
        body { font-family: "Liberation Sans", sans-serif; font-size: 11pt; color: #111827; }
        h1 { font-size: 16pt; }
        h2 { font-size: 13pt; margin-top: 12px; }
        table { width: 100%; border-collapse: collapse; margin-top: 8px; }
        th, td { border: 1px solid #94a3b8; padding: 6px 8px; text-align: left; }
        figure { margin: 12px 0; }
        figcaption { font-size: 9pt; color: #475569; }
      </style>
    </head>
    <body>
      <h1>Tài liệu hỗ trợ tiếp cận PDF/UA-1</h1>
      <p>Cấu trúc thẻ ngữ nghĩa đầy đủ giúp trình đọc màn hình đọc chính xác nội dung tiếng Việt.</p>
      <h2>Bảng dữ liệu có tiêu đề</h2>
      <table>
        <thead>
          <tr><th>Tiêu chí</th><th>Trạng thái</th></tr>
        </thead>
        <tbody>
          <tr><td>Cây cấu trúc /StructTreeRoot</td><td>Đã kích hoạt</td></tr>
          <tr><td>Ngôn ngữ tài liệu /Lang</td><td>vi-VN</td></tr>
        </tbody>
      </table>
      <h2>Biểu đồ minh họa</h2>
      <figure>
        <svg width="140" height="40" viewBox="0 0 140 40" role="img" aria-label="Biểu đồ thanh minh họa">
          <rect x="4" y="16" width="28" height="20" fill="#0c6b6b" />
          <rect x="40" y="8" width="28" height="28" fill="#0f766e" />
          <rect x="76" y="4" width="28" height="32" fill="#14b8a6" />
        </svg>
        <figcaption>Hình 1: Biểu đồ thanh kiểm chuẩn PDF/UA.</figcaption>
      </figure>
    </body>
    </html>
    """;

string streamingHtml = BuildMultiPageTableHtml(rowCount: 75);
string objStmHtml = BuildMultiPageTableHtml(rowCount: 45);

byte[] rsaPfxBytes = CreateSelfSignedRsaPfx("conformance-pfx");

var commonMetadata = new PdfDocumentMetadata
{
    Title = "Muonroi.Pdf Conformance Suite",
    Author = "Muonroi Framework",
    Subject = "Automated External PDF Spec Conformance Verification",
    Keywords = "pdf,conformance,qpdf,verapdf,muonroi",
    Creator = "PdfConformanceRunner",
    Language = "vi-VN"
};

var samples = new (string FileName, string Html, PdfRenderOptions Options)[]
{
    (
        "standard.pdf",
        standardHtml,
        new PdfRenderOptions
        {
            WriterMode = PdfWriterMode.Buffered,
            Metadata = commonMetadata
        }
    ),
    (
        "pdfa2b.pdf",
        pdfA2bHtml,
        new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA2b,
            Metadata = commonMetadata with { Title = "Muonroi PDF/A-2b Conformance Sample" }
        }
    ),
    (
        "pdfua.pdf",
        pdfUaHtml,
        new PdfRenderOptions
        {
            EnableTaggedPdf = true,
            Metadata = commonMetadata with { Title = "Muonroi PDF/UA-1 Conformance Sample" }
        }
    ),
    (
        "pdfa2b-ua.pdf",
        pdfUaHtml,
        new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA2b,
            EnableTaggedPdf = true,
            Metadata = commonMetadata with { Title = "Muonroi PDF/A-2b + PDF/UA-1 Sample" }
        }
    ),
    (
        "aes128.pdf",
        standardHtml,
        new PdfRenderOptions
        {
            Encryption = new PdfEncryptionOptions
            {
                Algorithm = PdfEncryptionAlgorithm.Aes128,
                UserPassword = "user123",
                OwnerPassword = "owner456"
            }
        }
    ),
    (
        "aes256.pdf",
        standardHtml,
        new PdfRenderOptions
        {
            Encryption = new PdfEncryptionOptions
            {
                Algorithm = PdfEncryptionAlgorithm.Aes256,
                UserPassword = "user123",
                OwnerPassword = "owner456"
            }
        }
    ),
    (
        "pades-b.pdf",
        standardHtml,
        new PdfRenderOptions
        {
            Metadata = commonMetadata with { Title = "Muonroi PAdES-B Signed Sample" },
            Signature = new PdfSignatureOptions
            {
                CertificatePfxBytes = rsaPfxBytes,
                CertificatePassword = "conformance-pfx",
                FieldName = "ConformanceSig",
                Reason = "External Conformance Verification",
                Location = "Ho Chi Minh City, VN",
                ContactInfo = "security@muonroi.com",
                UseCadesDetached = true,
                Appearance = new PdfSignatureAppearance
                {
                    PageIndex = 0,
                    X = 36f,
                    Y = 440f,
                    Width = 220f,
                    Height = 68f,
                    Title = "Digitally Signed"
                }
            }
        }
    ),
    (
        "streaming.pdf",
        streamingHtml,
        new PdfRenderOptions
        {
            WriterMode = PdfWriterMode.Streaming,
            Metadata = commonMetadata with { Title = "Muonroi Streaming Multi-Page Sample" }
        }
    ),
    (
        "objstm.pdf",
        objStmHtml,
        new PdfRenderOptions
        {
            WriterMode = PdfWriterMode.CompressedObjectStreams,
            Metadata = commonMetadata with { Title = "Muonroi Compressed Object Streams Sample" }
        }
    )
};

var results = new List<(string FileName, int PageCount, long ByteSize)>(samples.Length);

foreach ((string fileName, string html, PdfRenderOptions options) in samples)
{
    (byte[] bytes, PdfRenderResult metadata) = await MPdf.RenderToBytesAsync(html, options).ConfigureAwait(false);
    string filePath = Path.Combine(outputDir, fileName);
    await File.WriteAllBytesAsync(filePath, bytes).ConfigureAwait(false);
    results.Add((fileName, metadata.PageCount, bytes.LongLength));
}

Console.WriteLine($"Generated {results.Count} conformance PDFs in: {Path.GetFullPath(outputDir)}");
Console.WriteLine();
Console.WriteLine($"{"Filename",-20} {"Pages",8} {"Bytes",12}");
Console.WriteLine(new string('-', 42));

long totalBytes = 0;
foreach ((string fileName, int pageCount, long byteSize) in results)
{
    totalBytes += byteSize;
    Console.WriteLine(
        string.Create(CultureInfo.InvariantCulture, $"{fileName,-20} {pageCount,8} {byteSize,12:N0}"));
}

Console.WriteLine(new string('-', 42));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{"TOTAL",-20} {string.Empty,8} {totalBytes,12:N0}"));

static byte[] CreateSelfSignedRsaPfx(string password)
{
    using RSA rsa = RSA.Create(2048);
    var req = new CertificateRequest(
        "CN=Muonroi Conformance Signer, O=Muonroi Framework, C=VN",
        rsa,
        HashAlgorithmName.SHA256,
        RSASignaturePadding.Pkcs1);
    using X509Certificate2 cert = req.CreateSelfSigned(
        DateTimeOffset.UtcNow.AddDays(-1),
        DateTimeOffset.UtcNow.AddYears(1));
    return cert.Export(X509ContentType.Pfx, password);
}

static string BuildMultiPageTableHtml(int rowCount)
{
    var sb = new StringBuilder(rowCount * 128 + 512);
    sb.Append("""
        <!DOCTYPE html>
        <html lang="vi">
        <head>
          <meta charset="utf-8" />
          <style>
            body { font-family: "Liberation Sans", sans-serif; font-size: 10pt; color: #1e293b; }
            h1 { font-size: 14pt; margin-bottom: 8px; }
            table { width: 100%; border-collapse: collapse; }
            thead { display: table-header-group; }
            th, td { border: 1px solid #cbd5e1; padding: 5px 7px; text-align: left; }
            th { background-color: #e2e8f0; }
          </style>
        </head>
        <body>
          <h1>Bảng kê chi tiết nhiều trang — Kiểm chuẩn Muonroi.Pdf</h1>
          <table>
            <thead>
              <tr><th>STT</th><th>Mã chứng từ</th><th>Diễn giải tiếng Việt</th><th>Số tiền (VND)</th></tr>
            </thead>
            <tbody>
        """);

    for (int i = 1; i <= rowCount; i++)
    {
        sb.Append(string.Create(
            CultureInfo.InvariantCulture,
            $"<tr><td>{i}</td><td>CT-2026-{i:D4}</td><td>Giao dịch kiểm chuẩn số {i} — Hóa đơn điện tử</td><td>{i * 125_000:N0}</td></tr>\n"));
    }

    sb.Append("""
            </tbody>
          </table>
        </body>
        </html>
        """);
    return sb.ToString();
}
