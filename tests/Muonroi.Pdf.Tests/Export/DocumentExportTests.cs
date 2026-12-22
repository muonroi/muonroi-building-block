using System.Xml.Linq;
using Muonroi.Pdf.Export;

namespace Muonroi.Pdf.Tests.Export;

public sealed class DocumentExportTests
{
    [Fact]
    public async Task Xlsx_Invoice_ValidPackage_TypedNumbersAndSumFormula()
    {
        byte[] bytes = await ExportTestHelpers.ExportAsync(
            ExportTestHelpers.InvoiceHtml, DocumentExportFormat.Xlsx);
        Dictionary<string, XDocument> parts = ExportTestHelpers.OpenPackage(bytes);

        parts.Should().ContainKey("xl/workbook.xml");
        parts.Should().ContainKey("xl/worksheets/sheet1.xml");
        parts.Should().ContainKey("xl/styles.xml");

        XDocument sheet = parts["xl/worksheets/sheet1.xml"];
        string text = ExportTestHelpers.AllText(sheet);
        text.Should().Contain("HÓA ĐƠN BÁN HÀNG");
        text.Should().Contain("Gạo thơm đặc sản");
        text.Should().Contain("Tổng cộng");

        var cells = ExportTestHelpers.SheetCells(sheet);
        // Typed numeric cells (Vietnamese thousand separators), not text.
        cells.Values.Should().Contain(c => c.Value == "250000");
        cells.Values.Should().Contain(c => c.Value == "900000");
        // Footer total is a live SUM formula with the authored total cached.
        var total = cells.Values.Single(c => c.Formula is not null);
        total.Formula.Should().MatchRegex(@"^SUM\(E\d+:E\d+\)$");
        total.Value.Should().Be("1195000");

        // Header repeat (print titles) + freeze panes + auto filter.
        ExportTestHelpers.AllText(parts["xl/workbook.xml"]); // well-formed (already parsed)
        parts["xl/workbook.xml"].ToString().Should().Contain("_xlnm.Print_Titles");
        ExportTestHelpers.Elements(sheet, "pane").Should().ContainSingle()
            .Which.Attribute("state")!.Value.Should().Be("frozen");
        ExportTestHelpers.Elements(sheet, "autoFilter").Should().ContainSingle();
        // Footer label merged across 4 columns.
        ExportTestHelpers.Elements(sheet, "mergeCell")
            .Select(m => m.Attribute("ref")!.Value)
            .Should().Contain(r => r.StartsWith("A") && r.Contains(":D"));
    }

    [Fact]
    public async Task Docx_Invoice_ValidPackage_HeadingsAndRepeatingHeader()
    {
        byte[] bytes = await ExportTestHelpers.ExportAsync(
            ExportTestHelpers.InvoiceHtml, DocumentExportFormat.Docx);
        Dictionary<string, XDocument> parts = ExportTestHelpers.OpenPackage(bytes);

        parts.Should().ContainKey("word/document.xml");
        parts.Should().ContainKey("word/styles.xml");
        parts.Should().ContainKey("word/numbering.xml");

        XDocument document = parts["word/document.xml"];
        string text = ExportTestHelpers.AllText(document);
        text.Should().Contain("HÓA ĐƠN BÁN HÀNG");
        text.Should().Contain("Bảng kê hàng hóa, dịch vụ");
        text.Should().Contain("1.195.000 ₫");
        text.Should().Contain("Cảm ơn quý khách đã mua hàng!");

        // Heading style applied; table present with repeating header row.
        ExportTestHelpers.Elements(document, "pStyle")
            .Select(s => s.Attributes().Single().Value)
            .Should().Contain("Heading1");
        ExportTestHelpers.Elements(document, "tbl").Should().ContainSingle();
        ExportTestHelpers.Elements(document, "tblHeader").Should().ContainSingle();
        // Footer label spans 4 columns.
        ExportTestHelpers.Elements(document, "gridSpan")
            .Select(s => s.Attributes().Single().Value)
            .Should().Contain("4");
    }

    [Fact]
    public async Task SameHtml_RendersPdfAndExportsOffice()
    {
        (byte[] pdf, PdfRenderResult pdfMeta) =
            await MPdf.RenderToBytesAsync(ExportTestHelpers.InvoiceHtml);
        pdfMeta.PageCount.Should().BeGreaterThan(0);
        Encoding.ASCII.GetString(pdf, 0, 4).Should().Be("%PDF");

        byte[] xlsx = await ExportTestHelpers.ExportAsync(
            ExportTestHelpers.InvoiceHtml, DocumentExportFormat.Xlsx);
        byte[] docx = await ExportTestHelpers.ExportAsync(
            ExportTestHelpers.InvoiceHtml, DocumentExportFormat.Docx);
        ExportTestHelpers.OpenPackage(xlsx);
        ExportTestHelpers.OpenPackage(docx);
    }

    [Fact]
    public async Task MergedCells_RowspanAndColspan_BothFormats()
    {
        const string html = """
            <table>
              <thead><tr><th rowspan="2">Nhóm</th><th colspan="2">Chi tiết</th></tr>
              <tr><th>Tên</th><th>Giá trị</th></tr></thead>
              <tbody>
                <tr><td rowspan="2">A</td><td>x</td><td>1</td></tr>
                <tr><td>y</td><td>2</td></tr>
              </tbody>
            </table>
            """;

        byte[] xlsx = await ExportTestHelpers.ExportAsync(html, DocumentExportFormat.Xlsx);
        XDocument sheet = ExportTestHelpers.OpenPackage(xlsx)["xl/worksheets/sheet1.xml"];
        var merges = ExportTestHelpers.Elements(sheet, "mergeCell")
            .Select(m => m.Attribute("ref")!.Value).ToList();
        merges.Should().Contain("A1:A2"); // header rowspan
        merges.Should().Contain("B1:C1"); // header colspan
        merges.Should().Contain("A3:A4"); // data rowspan

        byte[] docx = await ExportTestHelpers.ExportAsync(html, DocumentExportFormat.Docx);
        XDocument document = ExportTestHelpers.OpenPackage(docx)["word/document.xml"];
        ExportTestHelpers.Elements(document, "gridSpan")
            .Select(s => s.Attributes().Single().Value).Should().Contain("2");
        var vMerges = ExportTestHelpers.Elements(document, "vMerge").ToList();
        vMerges.Should().Contain(v => v.Attributes()
            .Any(a => a.Name.LocalName == "val" && a.Value == "restart"));
        vMerges.Should().Contain(v => !v.Attributes().Any(a => a.Name.LocalName == "val"));
        ExportTestHelpers.AllText(document).Should().Contain("Nhóm").And.Contain("Chi tiết");
    }

    [Fact]
    public async Task Lists_BecomeWordNumbering_AndExcelPrefixes()
    {
        const string html = """
            <h2>Điều khoản</h2>
            <ol><li>Thanh toán trong 30 ngày</li><li>Giao hàng tận nơi</li></ol>
            <ul><li>Bảo hành 12 tháng</li></ul>
            """;

        byte[] docx = await ExportTestHelpers.ExportAsync(html, DocumentExportFormat.Docx);
        Dictionary<string, XDocument> parts = ExportTestHelpers.OpenPackage(docx);
        ExportTestHelpers.Elements(parts["word/document.xml"], "numPr").Should().HaveCount(3);
        ExportTestHelpers.Elements(parts["word/numbering.xml"], "abstractNum").Should().HaveCount(2);

        byte[] xlsx = await ExportTestHelpers.ExportAsync(html, DocumentExportFormat.Xlsx);
        string text = ExportTestHelpers.AllText(
            ExportTestHelpers.OpenPackage(xlsx)["xl/worksheets/sheet1.xml"]);
        text.Should().Contain("1. Thanh toán trong 30 ngày");
        text.Should().Contain("• Bảo hành 12 tháng");
    }

    [Fact]
    public async Task Options_SheetNameSanitized_TitleInCoreProperties()
    {
        var options = new DocumentExportOptions
        {
            Title = "Báo cáo: doanh thu/tháng [2026] — bản rất dài vượt quá giới hạn",
        };
        byte[] xlsx = await ExportTestHelpers.ExportAsync(
            ExportTestHelpers.InvoiceHtml, DocumentExportFormat.Xlsx, options);
        Dictionary<string, XDocument> parts = ExportTestHelpers.OpenPackage(xlsx);

        string sheetName = ExportTestHelpers.Elements(parts["xl/workbook.xml"], "sheet")
            .Single().Attribute("name")!.Value;
        sheetName.Length.Should().BeLessThanOrEqualTo(31);
        sheetName.Should().NotContainAny(":", "/", "[", "]");
        ExportTestHelpers.Elements(parts["docProps/core.xml"], "title")
            .Single().Value.Should().Be(options.Title);
    }

    [Fact]
    public async Task DetectNumbersOff_KeepsAuthoredText()
    {
        byte[] xlsx = await ExportTestHelpers.ExportAsync(
            ExportTestHelpers.InvoiceHtml, DocumentExportFormat.Xlsx,
            new DocumentExportOptions { DetectNumbers = false });
        XDocument sheet = ExportTestHelpers.OpenPackage(xlsx)["xl/worksheets/sheet1.xml"];
        var cells = ExportTestHelpers.SheetCells(sheet);
        cells.Values.Should().OnlyContain(c => c.Value == null && c.Formula == null);
        ExportTestHelpers.AllText(sheet).Should().Contain("1.195.000 ₫");
    }

    [Fact]
    public async Task EmptyHtml_StillProducesValidFiles()
    {
        foreach (DocumentExportFormat format in Enum.GetValues<DocumentExportFormat>())
        {
            byte[] bytes = await ExportTestHelpers.ExportAsync("", format);
            ExportTestHelpers.OpenPackage(bytes);
        }
    }

    [Fact]
    public async Task Result_MetadataDescribesFile()
    {
        (byte[] bytes, DocumentExportResult meta) = await MDocumentExport.ExportToExcelAsync(
            ExportTestHelpers.InvoiceHtml);
        meta.ContentType.Should().Be(
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        meta.FileExtension.Should().Be(".xlsx");
        meta.TableCount.Should().Be(1);
        meta.DataRowCount.Should().Be(3);
        meta.ByteCount.Should().Be(bytes.Length);

        (_, DocumentExportResult wordMeta) = await MDocumentExport.ExportToWordAsync(
            ExportTestHelpers.InvoiceHtml);
        wordMeta.FileExtension.Should().Be(".docx");
        wordMeta.ContentType.Should().Contain("wordprocessingml");
    }

    [Fact]
    public void Di_AddPdf_RegistersDocumentExporter()
    {
        var services = new ServiceCollection();
        services.AddPdf();
        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<IDocumentExporter>().Should().NotBeNull();
    }
}
