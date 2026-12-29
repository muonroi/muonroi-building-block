using System.Text;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;

namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// ISO 19005-4 (PDF/A-4/-4e/-4f), ISO 14289-2 (PDF/UA-2), ISO 15930-7 (PDF/X-4)
/// and the structural <see cref="PdfValidator"/>, exercised on a Vietnamese
/// VAT invoice (hóa đơn GTGT) for every conformance level plus unhappy cases.
/// </summary>
public sealed class PdfStandardsTests
{
    private const string InvoiceHtml = """
        <html><head><style>
          body { font-family: sans-serif; }
          table { border-collapse: collapse; width: 100%; }
          th, td { border: 1px solid #999; padding: 6px; }
          th { background: #eef; }
        </style></head><body>
          <h1>HÓA ĐƠN GIÁ TRỊ GIA TĂNG</h1>
          <p>Mẫu số: 01GTKT0/001 — Ký hiệu: AA/26E — Số: 0000123</p>
          <p>Đơn vị bán hàng: CÔNG TY TNHH MUONROI VIỆT NAM</p>
          <p>Mã số thuế: 0312345678 — Địa chỉ: Quận 1, Thành phố Hồ Chí Minh</p>
          <table>
            <thead><tr><th>STT</th><th>Tên hàng hóa, dịch vụ</th><th>Số lượng</th><th>Đơn giá</th><th>Thành tiền</th></tr></thead>
            <tbody>
              <tr><td>1</td><td>Dịch vụ phần mềm Muonroi.Pdf</td><td>1</td><td>10.000.000</td><td>10.000.000</td></tr>
              <tr><td>2</td><td>Hỗ trợ kỹ thuật 12 tháng</td><td>2</td><td>2.500.000</td><td>5.000.000</td></tr>
            </tbody>
          </table>
          <p>Cộng tiền hàng: 15.000.000 VNĐ — Thuế GTGT 10%: 1.500.000 VNĐ</p>
          <p><strong>Tổng cộng tiền thanh toán: 16.500.000 VNĐ</strong></p>
          <p>Số tiền viết bằng chữ: Mười sáu triệu năm trăm nghìn đồng chẵn.</p>
        </body></html>
        """;

    private static PdfDocumentMetadata InvoiceMetadata => new()
    {
        Title = "Hóa đơn GTGT số 0000123",
        Author = "Công ty TNHH Muonroi Việt Nam",
        Subject = "Hóa đơn giá trị gia tăng",
        Keywords = "hóa đơn,GTGT,VAT",
        Creator = "Muonroi Billing",
        Language = "vi-VN"
    };

    private static async Task<byte[]> Render(PdfRenderOptions options)
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(InvoiceHtml, options);
        return pdf;
    }

    private static string Latin1(byte[] pdf) => Encoding.Latin1.GetString(pdf);
    private static string Utf8(byte[] pdf) => Encoding.UTF8.GetString(pdf);

    private static void AssertValid(byte[] pdf, PdfValidationProfile profile)
    {
        PdfValidationReport report = PdfValidator.Validate(pdf, profile);
        Assert.True(report.IsValid,
            $"{profile} should validate cleanly, got: " +
            string.Join("; ", report.Issues.Select(i => $"[{i.Severity}] {i.Code}: {i.Message}")));
    }

    // ── PDF/A-4 family ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(PdfAConformance.PdfA4, null, PdfValidationProfile.PdfA4)]
    [InlineData(PdfAConformance.PdfA4e, "E", PdfValidationProfile.PdfA4e)]
    [InlineData(PdfAConformance.PdfA4f, "F", PdfValidationProfile.PdfA4f)]
    public async Task PdfA4Family_Invoice_Pdf20HeaderXmpOutputIntentAndValidatorClean(
        PdfAConformance conformance, string? level, PdfValidationProfile profile)
    {
        byte[] pdf = await Render(new PdfRenderOptions
        {
            Conformance = conformance,
            Metadata = InvoiceMetadata
        });

        Assert.StartsWith("%PDF-2.0", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("<pdfaid:part>4</pdfaid:part>", Utf8(pdf), StringComparison.Ordinal);
        Assert.Contains("<pdfaid:rev>2020</pdfaid:rev>", Utf8(pdf), StringComparison.Ordinal);
        if (level is null)
            Assert.DoesNotContain("pdfaid:conformance", Utf8(pdf), StringComparison.Ordinal);
        else
            Assert.Contains($"<pdfaid:conformance>{level}</pdfaid:conformance>", Utf8(pdf), StringComparison.Ordinal);
        Assert.Contains("/OutputIntents [", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/S /GTS_PDFA1", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/DestOutputProfile", Latin1(pdf), StringComparison.Ordinal);
        // ISO 19005-4 §6.1.3: Info limited to /ModDate; title only in XMP.
        Assert.DoesNotContain("/Title <", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("Hóa đơn GTGT số 0000123", Utf8(pdf), StringComparison.Ordinal);

        AssertValid(pdf, profile);
    }

    [Fact]
    public async Task PdfA4f_ArbitraryXmlAttachment_EmbeddedAndValid()
    {
        byte[] pdf = await Render(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA4f,
            Metadata = InvoiceMetadata,
            Attachments =
            [
                new PdfAttachment
                {
                    FileName = "hoa-don.xml",
                    MimeType = "text/xml",
                    Description = "Dữ liệu hóa đơn điện tử XML",
                    Relationship = PdfAttachmentRelationship.Data,
                    Data = Encoding.UTF8.GetBytes("<HDon><DLHDon>0000123</DLHDon></HDon>")
                }
            ]
        });

        Assert.Contains("/AF [", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/AFRelationship /Data", Latin1(pdf), StringComparison.Ordinal);
        AssertValid(pdf, PdfValidationProfile.PdfA4f);
    }

    [Fact]
    public async Task PdfA4_PdfA4Attachment_Accepted_NonPdfAAttachment_Rejected()
    {
        byte[] inner = await Render(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA4,
            Metadata = InvoiceMetadata
        });
        byte[] outer = await Render(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA4,
            Metadata = InvoiceMetadata,
            Attachments =
            [
                new PdfAttachment
                {
                    FileName = "ban-goc.pdf",
                    MimeType = "application/pdf",
                    Description = "Bản gốc PDF/A-4",
                    Relationship = PdfAttachmentRelationship.Source,
                    Data = inner
                }
            ]
        });
        AssertValid(outer, PdfValidationProfile.PdfA4);

        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(() => Render(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA4,
            Metadata = InvoiceMetadata,
            Attachments =
            [
                new PdfAttachment { FileName = "data.xml", MimeType = "text/xml", Data = "<x/>"u8.ToArray() }
            ]
        }));
        Assert.Equal("PDFA-ATTACHMENT-CONFLICT", ex.RuleId);
    }

    [Theory]
    [InlineData(PdfAConformance.PdfA4)]
    [InlineData(PdfAConformance.PdfA4e)]
    [InlineData(PdfAConformance.PdfA4f)]
    public async Task PdfA4Family_WithEncryption_Rejected(PdfAConformance conformance)
    {
        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(() => Render(new PdfRenderOptions
        {
            Conformance = conformance,
            Metadata = InvoiceMetadata,
            Encryption = new PdfEncryptionOptions { UserPassword = "secret" }
        }));
        Assert.Equal("PDFA-ENCRYPT-CONFLICT", ex.RuleId);
    }

    [Fact]
    public async Task FacturX_WithPdfA4f_Rejected_RequiresPdfA3()
    {
        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(() => Render(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA4f,
            Metadata = InvoiceMetadata,
            FacturX = new PdfFacturXOptions { Xml = "<Invoice/>"u8.ToArray() }
        }));
        Assert.Equal("FACTURX-PDFA-CONFLICT", ex.RuleId);
    }

    // ── PDF/UA-2 ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task PdfUa2_Invoice_NamespaceRolesLangTitleAndValidatorClean()
    {
        byte[] pdf = await Render(new PdfRenderOptions
        {
            UaConformance = PdfUaConformance.PdfUa2,
            Metadata = InvoiceMetadata
        });

        Assert.StartsWith("%PDF-2.0", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("<pdfuaid:part>2</pdfuaid:part>", Utf8(pdf), StringComparison.Ordinal);
        Assert.Contains("<pdfuaid:rev>2024</pdfuaid:rev>", Utf8(pdf), StringComparison.Ordinal);
        Assert.Contains("/MarkInfo << /Marked true >>", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/Namespaces [", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("http://iso.org/pdf2/ssn", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/Lang (vi-VN)", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/DisplayDocTitle true", Latin1(pdf), StringComparison.Ordinal);
        // Table regrouping + header scope.
        Assert.Contains("/S /Table", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/S /TR", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/Scope /Column", Latin1(pdf), StringComparison.Ordinal);

        AssertValid(pdf, PdfValidationProfile.PdfUa2);
    }

    [Fact]
    public async Task PdfA4PlusPdfUa2_CombinedArchivalAccessible_ValidatesBoth()
    {
        byte[] pdf = await Render(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA4,
            UaConformance = PdfUaConformance.PdfUa2,
            Metadata = InvoiceMetadata
        });
        AssertValid(pdf, PdfValidationProfile.PdfA4);
        AssertValid(pdf, PdfValidationProfile.PdfUa2);
    }

    [Fact]
    public async Task PdfUa1_LegacyEnableTaggedPdf_StillWorks()
    {
        byte[] pdf = await Render(new PdfRenderOptions
        {
            EnableTaggedPdf = true,
            Metadata = InvoiceMetadata
        });
        Assert.Contains("<pdfuaid:part>1</pdfuaid:part>", Utf8(pdf), StringComparison.Ordinal);
        Assert.Contains("/DisplayDocTitle true", Latin1(pdf), StringComparison.Ordinal);
        AssertValid(pdf, PdfValidationProfile.PdfUa1);
    }

    [Fact]
    public async Task PdfUa2_MissingLanguageOrTitle_TypedRejection()
    {
        PdfFormatException langEx = await Assert.ThrowsAsync<PdfFormatException>(() => Render(new PdfRenderOptions
        {
            UaConformance = PdfUaConformance.PdfUa2,
            Metadata = InvoiceMetadata with { Language = null }
        }));
        Assert.Equal("PDFUA2-LANG-MISSING", langEx.RuleId);

        PdfFormatException titleEx = await Assert.ThrowsAsync<PdfFormatException>(() => Render(new PdfRenderOptions
        {
            UaConformance = PdfUaConformance.PdfUa2,
            Metadata = InvoiceMetadata with { Title = null }
        }));
        Assert.Equal("PDFUA2-TITLE-MISSING", titleEx.RuleId);
    }

    [Fact]
    public async Task PdfUa2_ImageWithoutAlt_Rejected_WithAlt_Accepted()
    {
        const string png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEElEQVR42mM4oaEBRwzEcQDRQxGBoNNuZAAAAABJRU5ErkJggg==";
        var options = new PdfRenderOptions
        {
            UaConformance = PdfUaConformance.PdfUa2,
            Metadata = InvoiceMetadata
        };

        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(async () =>
            await MPdf.RenderToBytesAsync(
                $"<html><body><h1>Hóa đơn</h1><img src=\"{png}\" width=\"40\" height=\"40\"/></body></html>", options));
        Assert.Equal("PDFUA2-FIGURE-ALT", ex.RuleId);

        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            $"<html><body><h1>Hóa đơn</h1><img src=\"{png}\" alt=\"Mã QR tra cứu hóa đơn\" width=\"40\" height=\"40\"/></body></html>",
            options);
        Assert.Contains("/Alt", Latin1(pdf), StringComparison.Ordinal);
        AssertValid(pdf, PdfValidationProfile.PdfUa2);
    }

    [Fact]
    public async Task PdfUa2_TableWithoutHeaderCells_Rejected()
    {
        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(async () =>
            await MPdf.RenderToBytesAsync(
                "<html><body><h1>Bảng kê</h1><table><tr><td>Chỉ có ô dữ liệu</td><td>1.000</td></tr></table></body></html>",
                new PdfRenderOptions
                {
                    UaConformance = PdfUaConformance.PdfUa2,
                    Metadata = InvoiceMetadata
                }));
        Assert.Equal("PDFUA2-TABLE-HEADER", ex.RuleId);
    }

    [Fact]
    public async Task PdfUa2_WithPdfA3b_ConflictRejected()
    {
        PdfFormatException ex = await Assert.ThrowsAsync<PdfFormatException>(() => Render(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA3b,
            UaConformance = PdfUaConformance.PdfUa2,
            Metadata = InvoiceMetadata
        }));
        Assert.Equal("PDFUA2-PDFA-CONFLICT", ex.RuleId);
    }

    // ── PDF/X-4 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task PdfX4_Invoice_BasicEnvelopeAndValidatorClean()
    {
        byte[] pdf = await Render(new PdfRenderOptions
        {
            XConformance = PdfXConformance.PdfX4,
            Metadata = InvoiceMetadata
        });

        Assert.StartsWith("%PDF-1.6", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("<pdfxid:GTS_PDFXVersion>PDF/X-4:2010</pdfxid:GTS_PDFXVersion>", Utf8(pdf), StringComparison.Ordinal);
        Assert.Contains("/GTS_PDFXVersion (PDF/X-4:2010)", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/Trapped /False", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/S /GTS_PDFX", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/TrimBox [", Latin1(pdf), StringComparison.Ordinal);
        Assert.Contains("/BleedBox [", Latin1(pdf), StringComparison.Ordinal);
        AssertValid(pdf, PdfValidationProfile.PdfX4);
    }

    [Fact]
    public async Task PdfX4_Conflicts_TypedRejections()
    {
        PdfFormatException enc = await Assert.ThrowsAsync<PdfFormatException>(() => Render(new PdfRenderOptions
        {
            XConformance = PdfXConformance.PdfX4,
            Metadata = InvoiceMetadata,
            Encryption = new PdfEncryptionOptions { UserPassword = "secret" }
        }));
        Assert.Equal("PDFX-ENCRYPT-CONFLICT", enc.RuleId);

        PdfFormatException title = await Assert.ThrowsAsync<PdfFormatException>(() => Render(new PdfRenderOptions
        {
            XConformance = PdfXConformance.PdfX4,
            Metadata = InvoiceMetadata with { Title = null }
        }));
        Assert.Equal("PDFX-TITLE-MISSING", title.RuleId);

        PdfFormatException combo = await Assert.ThrowsAsync<PdfFormatException>(() => Render(new PdfRenderOptions
        {
            XConformance = PdfXConformance.PdfX4,
            Conformance = PdfAConformance.PdfA4,
            Metadata = InvoiceMetadata
        }));
        Assert.Equal("PDFX-CONFORMANCE-CONFLICT", combo.RuleId);
    }

    // ── PdfValidator unhappy paths ───────────────────────────────────────────

    [Fact]
    public async Task Validator_PlainPdfAgainstPdfA4_ReportsTypedIssues()
    {
        byte[] pdf = await Render(new PdfRenderOptions { Metadata = InvoiceMetadata });
        PdfValidationReport report = PdfValidator.Validate(pdf, PdfValidationProfile.PdfA4);

        Assert.False(report.IsValid);
        Assert.Equal("1.7", report.PdfVersion);
        Assert.True(report.PageCount >= 1);
        Assert.Contains(report.Issues, i => i.Code == "PDFA4-VERSION" && i.Severity == PdfValidationSeverity.Error);
        Assert.Contains(report.Issues, i => i.Code == "PDFA4-XMP-MISSING");
        Assert.Contains(report.Issues, i => i.Code == "PDFA4-OUTPUT-INTENT");
    }

    [Fact]
    public async Task Validator_PdfA2bAgainstPdfA4_WrongPartAndVersion()
    {
        byte[] pdf = await Render(new PdfRenderOptions
        {
            Conformance = PdfAConformance.PdfA2b,
            Metadata = InvoiceMetadata
        });
        AssertValid(pdf, PdfValidationProfile.PdfA2b);

        PdfValidationReport report = PdfValidator.Validate(pdf, PdfValidationProfile.PdfA4);
        Assert.False(report.IsValid);
        Assert.Contains(report.Issues, i => i.Code == "PDFA4-XMP-PART");
        Assert.Contains(report.Issues, i => i.Code == "PDFA4-XMP-REV");
        Assert.Contains(report.Issues, i => i.Code == "PDFA4-INFO-PRESENT");
    }

    [Fact]
    public async Task Validator_PlainPdfAgainstUa2AndX4_ReportsStructureAndBoxes()
    {
        byte[] pdf = await Render(new PdfRenderOptions { Metadata = InvoiceMetadata });

        PdfValidationReport ua = PdfValidator.Validate(pdf, PdfValidationProfile.PdfUa2);
        Assert.False(ua.IsValid);
        Assert.Contains(ua.Issues, i => i.Code == "PDFUA2-STRUCT-TREE");
        Assert.Contains(ua.Issues, i => i.Code == "PDFUA2-MARKINFO");

        PdfValidationReport x = PdfValidator.Validate(pdf, PdfValidationProfile.PdfX4);
        Assert.False(x.IsValid);
        Assert.Contains(x.Issues, i => i.Code == "PDFX4-TRIMBOX");
        Assert.Contains(x.Issues, i => i.Code == "PDFX4-INFO-GTS-VERSION");
    }

    [Fact]
    public void Validator_GarbageAndEmpty_NeverThrows()
    {
        PdfValidationReport garbage = PdfValidator.Validate(
            "not a pdf at all"u8.ToArray(), PdfValidationProfile.PdfA4);
        Assert.False(garbage.IsValid);
        Assert.Contains(garbage.Issues, i => i.Code == "PDF-HEADER");

        PdfValidationReport empty = PdfValidator.Validate(null, PdfValidationProfile.PdfUa2);
        Assert.False(empty.IsValid);
        Assert.Contains(empty.Issues, i => i.Code == "PDF-EMPTY");
    }

    [Fact]
    public async Task Validator_EncryptedPdfAgainstPdfA4_ReportsEncryption()
    {
        byte[] pdf = await Render(new PdfRenderOptions
        {
            Metadata = InvoiceMetadata,
            Encryption = new PdfEncryptionOptions { UserPassword = "secret", OwnerPassword = "owner" }
        });
        PdfValidationReport report = PdfValidator.Validate(pdf, PdfValidationProfile.PdfA4);
        Assert.False(report.IsValid);
        Assert.Contains(report.Issues, i => i.Code == "PDFA4-ENCRYPTED");
    }
}
