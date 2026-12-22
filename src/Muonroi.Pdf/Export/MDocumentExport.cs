using Muonroi.Pdf.Internal.Export;

namespace Muonroi.Pdf.Export;

/// <summary>
/// Zero-DI facade for HTML → Excel/Word export, mirroring <see cref="MPdf"/>:
/// the same HTML template that renders to PDF can be exported to .xlsx/.docx
/// in one call, with zero third-party dependencies.
/// </summary>
public static class MDocumentExport
{
    /// <summary>Creates a self-contained <see cref="IDocumentExporter"/> instance.</summary>
    public static IDocumentExporter Create() => new HtmlDocumentExporter();

    /// <summary>Exports HTML to a stream in the requested format.</summary>
    public static Task<DocumentExportResult> ExportAsync(
        string html,
        DocumentExportFormat format,
        Stream destination,
        DocumentExportOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Create().ExportAsync(html, format, destination, options, cancellationToken);

    /// <summary>Exports HTML to a byte array in the requested format.</summary>
    public static Task<(byte[] Bytes, DocumentExportResult Metadata)> ExportToBytesAsync(
        string html,
        DocumentExportFormat format,
        DocumentExportOptions? options = null,
        CancellationToken cancellationToken = default) =>
        Create().ExportToBytesAsync(html, format, options, cancellationToken);

    /// <summary>Exports HTML to an Excel workbook (.xlsx) byte array.</summary>
    public static Task<(byte[] Bytes, DocumentExportResult Metadata)> ExportToExcelAsync(
        string html,
        DocumentExportOptions? options = null,
        CancellationToken cancellationToken = default) =>
        ExportToBytesAsync(html, DocumentExportFormat.Xlsx, options, cancellationToken);

    /// <summary>Exports HTML to a Word document (.docx) byte array.</summary>
    public static Task<(byte[] Bytes, DocumentExportResult Metadata)> ExportToWordAsync(
        string html,
        DocumentExportOptions? options = null,
        CancellationToken cancellationToken = default) =>
        ExportToBytesAsync(html, DocumentExportFormat.Docx, options, cancellationToken);
}
