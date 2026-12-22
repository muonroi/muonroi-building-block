using System.Xml.Linq;
using Muonroi.Pdf.Export;

namespace Muonroi.Pdf.Tests.Export;

/// <summary>Shared fixtures/helpers for Excel/Word export tests.</summary>
internal static class ExportTestHelpers
{
    internal const string InvoiceHtml = """
        <!DOCTYPE html>
        <html lang="vi"><head><title>Hóa đơn bán hàng</title></head><body>
        <h1>HÓA ĐƠN BÁN HÀNG</h1>
        <p>Khách hàng: <strong>Công ty TNHH Thương mại Dịch vụ Ánh Dương</strong></p>
        <p>Địa chỉ: Số 123 đường Nguyễn Huệ, Quận 1, Thành phố Hồ Chí Minh</p>
        <table>
          <caption>Bảng kê hàng hóa, dịch vụ</caption>
          <thead><tr><th>STT</th><th>Tên hàng hóa</th><th>Số lượng</th><th>Đơn giá</th><th>Thành tiền</th></tr></thead>
          <tbody>
            <tr><td>1</td><td>Gạo thơm đặc sản</td><td>10</td><td>25.000 ₫</td><td>250.000 ₫</td></tr>
            <tr><td>2</td><td>Cà phê nguyên chất</td><td>5</td><td>180.000 ₫</td><td>900.000 ₫</td></tr>
            <tr><td>3</td><td>Đường cát trắng</td><td>2</td><td>22.500 ₫</td><td>45.000 ₫</td></tr>
          </tbody>
          <tfoot><tr><td colspan="4">Tổng cộng</td><td>1.195.000 ₫</td></tr></tfoot>
        </table>
        <p>Cảm ơn quý khách đã mua hàng!</p>
        </body></html>
        """;

    /// <summary>Opens the package, asserts every XML part is well-formed, returns parts by name.</summary>
    internal static Dictionary<string, XDocument> OpenPackage(byte[] bytes)
    {
        bytes.Length.Should().BeGreaterThan(0);
        // ZIP local-file signature — both .xlsx and .docx are OPC zip packages.
        bytes[0].Should().Be((byte)'P');
        bytes[1].Should().Be((byte)'K');

        var parts = new Dictionary<string, XDocument>();
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        zip.Entries.Should().NotBeEmpty();
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            using Stream stream = entry.Open();
            // XDocument.Load throws on malformed XML — this is the "opens cleanly" gate.
            parts[entry.FullName] = XDocument.Load(stream);
        }
        parts.Should().ContainKey("[Content_Types].xml");
        parts.Should().ContainKey("_rels/.rels");
        return parts;
    }

    /// <summary>All text nodes (w:t / spreadsheet t) of a part, concatenated in document order.</summary>
    internal static string AllText(XDocument part) =>
        string.Concat(part.Descendants()
            .Where(e => e.Name.LocalName == "t")
            .Select(e => e.Value));

    internal static IEnumerable<XElement> Elements(XDocument part, string localName) =>
        part.Descendants().Where(e => e.Name.LocalName == localName);

    /// <summary>Sheet cells keyed by reference (e.g. "E9"), with value/formula/text.</summary>
    internal static Dictionary<string, (string? Value, string? Formula, string Text)> SheetCells(
        XDocument sheet)
    {
        var cells = new Dictionary<string, (string?, string?, string)>();
        foreach (XElement cell in Elements(sheet, "c"))
        {
            string reference = cell.Attribute("r")!.Value;
            string? value = cell.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value;
            string? formula = cell.Elements().FirstOrDefault(e => e.Name.LocalName == "f")?.Value;
            string text = string.Concat(cell.Descendants()
                .Where(e => e.Name.LocalName == "t").Select(e => e.Value));
            cells[reference] = (value, formula, text);
        }
        return cells;
    }

    internal static async Task<byte[]> ExportAsync(
        string html, DocumentExportFormat format, DocumentExportOptions? options = null)
    {
        (byte[] bytes, DocumentExportResult metadata) =
            await MDocumentExport.ExportToBytesAsync(html, format, options);
        metadata.ByteCount.Should().Be(bytes.Length);
        metadata.Format.Should().Be(format);
        return bytes;
    }
}
