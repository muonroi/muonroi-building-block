namespace Muonroi.Pdf.Export;

/// <summary>Metadata returned after a successful Excel/Word export.</summary>
/// <param name="Format">Format that was produced.</param>
/// <param name="ByteCount">Bytes written to the destination stream.</param>
/// <param name="TableCount">Number of HTML tables found in the document.</param>
/// <param name="DataRowCount">Total data (non-header, non-footer) table rows exported.</param>
/// <param name="Elapsed">Wall-clock time spent parsing and writing.</param>
public sealed record DocumentExportResult(
    DocumentExportFormat Format,
    long ByteCount,
    int TableCount,
    int DataRowCount,
    TimeSpan Elapsed)
{
    /// <summary>IANA content type of the produced file.</summary>
    public string ContentType => Format.ContentType();

    /// <summary>File extension (with leading dot) of the produced file.</summary>
    public string FileExtension => Format.FileExtension();
}
