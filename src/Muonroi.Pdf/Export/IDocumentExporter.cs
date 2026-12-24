namespace Muonroi.Pdf.Export;

/// <summary>
/// Exports the same HTML document model used for PDF rendering to Excel (.xlsx)
/// or Word (.docx), using only BCL OpenXML (ZIP + XML) — no third-party dependencies.
/// Headings, paragraphs, lists and tables (header/data/total rows, merged cells)
/// are preserved; CSS layout is intentionally not reproduced — Office formats
/// reflow natively (automatic line wrap and page breaks).
/// </summary>
/// <remarks>Implementations are stateless and singleton-safe.</remarks>
public interface IDocumentExporter
{
    /// <summary>
    /// Exports <paramref name="html"/> in <paramref name="format"/>, writing directly
    /// to <paramref name="destination"/> (caller-owned, left open).
    /// </summary>
    Task<DocumentExportResult> ExportAsync(
        string html,
        DocumentExportFormat format,
        Stream destination,
        DocumentExportOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>Convenience overload that buffers the output and returns the bytes.</summary>
    Task<(byte[] Bytes, DocumentExportResult Metadata)> ExportToBytesAsync(
        string html,
        DocumentExportFormat format,
        DocumentExportOptions? options = null,
        CancellationToken cancellationToken = default);
}
