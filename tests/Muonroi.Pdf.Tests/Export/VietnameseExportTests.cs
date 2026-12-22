using System.Xml.Linq;
using Muonroi.Pdf.Export;

namespace Muonroi.Pdf.Tests.Export;

/// <summary>
/// Vietnamese standard tests for Excel/Word export: full tone-mark coverage,
/// Vietnamese number formats, and long-content overflow (wrap + page flow).
/// </summary>
public sealed class VietnameseExportTests
{
    // Every precomposed Vietnamese vowel/tone combination, lower + upper case.
    private const string AllDiacritics =
        "àáảãạăằắẳẵặâầấẩẫậèéẻẽẹêềếểễệìíỉĩịòóỏõọôồốổỗộơờớởỡợùúủũụưừứửữựỳýỷỹỵđ" +
        "ÀÁẢÃẠĂẰẮẲẴẶÂẦẤẨẪẬÈÉẺẼẸÊỀẾỂỄỆÌÍỈĨỊÒÓỎÕỌÔỒỐỔỖỘƠỜỚỞỠỢÙÚỦŨỤƯỪỨỬỮỰỲÝỶỸỴĐ";

    private const string Sentence =
        "Tiếng Việt là ngôn ngữ giàu thanh điệu: huyền, sắc, hỏi, ngã, nặng. " +
        "Đường đời đưa đẩy, người ơi hãy nhớ quê hương yêu dấu.";

    [Theory]
    [InlineData(DocumentExportFormat.Xlsx)]
    [InlineData(DocumentExportFormat.Docx)]
    public async Task FullDiacritics_RoundTripExact(DocumentExportFormat format)
    {
        string html = $"<h1>{Sentence}</h1><p>{AllDiacritics}</p>" +
                      $"<table><thead><tr><th>Chữ cái</th></tr></thead>" +
                      $"<tbody><tr><td>{AllDiacritics}</td></tr></tbody></table>";

        byte[] bytes = await ExportTestHelpers.ExportAsync(html, format);
        Dictionary<string, XDocument> parts = ExportTestHelpers.OpenPackage(bytes);
        string mainPart = format == DocumentExportFormat.Xlsx
            ? "xl/worksheets/sheet1.xml"
            : "word/document.xml";
        string text = ExportTestHelpers.AllText(parts[mainPart]);

        // Exact code-point round-trip: no stripping, no mojibake, no NFD decomposition.
        text.Should().Contain(Sentence);
        text.Should().Contain(AllDiacritics);
        text.Should().Contain("Đường đời đưa đẩy");
    }

    [Fact]
    public async Task VietnameseNumberFormats_BecomeTypedCells()
    {
        const string html = """
            <table>
              <thead><tr><th>Khoản mục</th><th>Giá trị</th></tr></thead>
              <tbody>
                <tr><td>Doanh thu</td><td>1.234.567,89</td></tr>
                <tr><td>Thuế suất</td><td>15%</td></tr>
                <tr><td>Tổng tiền</td><td>2.500.000 ₫</td></tr>
                <tr><td>Chiết khấu</td><td>(150.000)</td></tr>
                <tr><td>Ghi chú</td><td>1.234.567,89 đồng chẵn</td></tr>
              </tbody>
            </table>
            """;

        byte[] xlsx = await ExportTestHelpers.ExportAsync(html, DocumentExportFormat.Xlsx);
        Dictionary<string, XDocument> parts = ExportTestHelpers.OpenPackage(xlsx);
        var cells = ExportTestHelpers.SheetCells(parts["xl/worksheets/sheet1.xml"]);

        cells.Values.Should().Contain(c => c.Value == "1234567.89"); // 1.234.567,89
        cells.Values.Should().Contain(c => c.Value == "0.15");       // 15%
        cells.Values.Should().Contain(c => c.Value == "2500000");    // 2.500.000 ₫
        cells.Values.Should().Contain(c => c.Value == "-150000");    // (150.000)
        // Text that merely contains a number stays text.
        cells.Values.Should().Contain(c => c.Text.Contains("đồng chẵn") && c.Value == null);
        // Currency display format carries the đồng sign.
        parts["xl/styles.xml"].ToString().Should().Contain("₫");
    }

    [Fact]
    public async Task LongTable_OverflowHandling_HeaderRepeatsAndRowsFlow()
    {
        var sb = new StringBuilder();
        sb.Append("<h1>Báo cáo bán hàng chi tiết</h1><table><thead><tr>");
        sb.Append("<th>Mã đơn</th><th>Khách hàng</th><th>Mô tả sản phẩm</th><th>Số tiền</th>");
        sb.Append("</tr></thead><tbody>");
        const int rowCount = 300;
        for (int i = 1; i <= rowCount; i++)
        {
            sb.Append("<tr><td>ĐH-").Append(i).Append("</td><td>Khách hàng số ").Append(i)
              .Append("</td><td>Sản phẩm chất lượng cao, bảo hành dài hạn, giao hàng toàn quốc</td>")
              .Append("<td>").Append(i * 1000).Append("</td></tr>");
        }
        sb.Append("</tbody><tfoot><tr><td colspan=\"3\">Tổng cộng</td><td>45.150.000</td></tr></tfoot></table>");
        string html = sb.ToString();

        // Excel: every row present, print titles + freeze + fit-to-width pagination.
        byte[] xlsx = await ExportTestHelpers.ExportAsync(html, DocumentExportFormat.Xlsx);
        Dictionary<string, XDocument> xlsxParts = ExportTestHelpers.OpenPackage(xlsx);
        XDocument sheet = xlsxParts["xl/worksheets/sheet1.xml"];
        ExportTestHelpers.Elements(sheet, "row").Count().Should().BeGreaterThan(rowCount);
        xlsxParts["xl/workbook.xml"].ToString().Should().Contain("_xlnm.Print_Titles");
        ExportTestHelpers.Elements(sheet, "pageSetup").Single()
            .Attribute("fitToWidth")!.Value.Should().Be("1");
        ExportTestHelpers.Elements(sheet, "pageSetup").Single()
            .Attribute("fitToHeight")!.Value.Should().Be("0"); // flows over as many pages as needed
        var cells = ExportTestHelpers.SheetCells(sheet);
        cells.Values.Should().Contain(c => c.Formula != null && c.Formula.StartsWith("SUM(D"));

        // Word: header repeats on each page, rows are not locked to one page.
        byte[] docx = await ExportTestHelpers.ExportAsync(html, DocumentExportFormat.Docx);
        XDocument document = ExportTestHelpers.OpenPackage(docx)["word/document.xml"];
        ExportTestHelpers.Elements(document, "tr").Should().HaveCount(rowCount + 2);
        ExportTestHelpers.Elements(document, "tblHeader").Should().ContainSingle();
        ExportTestHelpers.Elements(document, "cantSplit").Should().BeEmpty();
        string text = ExportTestHelpers.AllText(document);
        text.Should().Contain("ĐH-1").And.Contain($"ĐH-{rowCount}");
    }

    [Fact]
    public async Task LongParagraph_WrapsInsteadOfTruncating()
    {
        string longText = string.Join(" ", Enumerable.Repeat(
            "Nội dung dài cần tự động xuống dòng khi xuất ra Excel và Word mà không bị cắt mất chữ.", 40));
        string html = $"<h1>Điều khoản sử dụng</h1><p>{longText}</p>";

        byte[] xlsx = await ExportTestHelpers.ExportAsync(html, DocumentExportFormat.Xlsx);
        Dictionary<string, XDocument> xlsxParts = ExportTestHelpers.OpenPackage(xlsx);
        // Full text preserved, wrap enabled, row height grown to fit wrapped lines.
        ExportTestHelpers.AllText(xlsxParts["xl/worksheets/sheet1.xml"])
            .Should().Contain(longText);
        xlsxParts["xl/styles.xml"].ToString().Should().Contain("wrapText=\"1\"");
        ExportTestHelpers.Elements(xlsxParts["xl/worksheets/sheet1.xml"], "row")
            .Should().Contain(r => r.Attribute("customHeight") != null);

        byte[] docx = await ExportTestHelpers.ExportAsync(html, DocumentExportFormat.Docx);
        XDocument document = ExportTestHelpers.OpenPackage(docx)["word/document.xml"];
        ExportTestHelpers.AllText(document).Should().Contain(longText);
        // Language tagged for Vietnamese spell-checking/hyphenation.
        document.ToString().Should().Contain("vi-VN");
    }

    [Fact]
    public async Task VietnameseSheetName_FromHtmlTitle()
    {
        byte[] xlsx = await ExportTestHelpers.ExportAsync(
            ExportTestHelpers.InvoiceHtml, DocumentExportFormat.Xlsx);
        Dictionary<string, XDocument> parts = ExportTestHelpers.OpenPackage(xlsx);
        ExportTestHelpers.Elements(parts["xl/workbook.xml"], "sheet")
            .Single().Attribute("name")!.Value.Should().Be("Hóa đơn bán hàng");
    }
}
