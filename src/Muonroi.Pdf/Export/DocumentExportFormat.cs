namespace Muonroi.Pdf.Export;

/// <summary>
/// Office document formats that can be produced from the same HTML document model
/// used for PDF rendering (<see cref="IMPdfService"/>).
/// </summary>
public enum DocumentExportFormat
{
    /// <summary>Excel workbook (.xlsx, SpreadsheetML).</summary>
    Xlsx,

    /// <summary>Word document (.docx, WordprocessingML).</summary>
    Docx,
}

/// <summary>Helpers describing a <see cref="DocumentExportFormat"/> for HTTP/file delivery.</summary>
public static class DocumentExportFormatExtensions
{
    /// <summary>IANA content type for the format.</summary>
    public static string ContentType(this DocumentExportFormat format) => format switch
    {
        DocumentExportFormat.Xlsx =>
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        DocumentExportFormat.Docx =>
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        // Unknown enum value is a caller bug; BCL argument exception is the contract.
#pragma warning disable MSTD0001
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown export format."),
#pragma warning restore MSTD0001
    };

    /// <summary>File extension including the leading dot (e.g. <c>.xlsx</c>).</summary>
    public static string FileExtension(this DocumentExportFormat format) => format switch
    {
        DocumentExportFormat.Xlsx => ".xlsx",
        DocumentExportFormat.Docx => ".docx",
        // Unknown enum value is a caller bug; BCL argument exception is the contract.
#pragma warning disable MSTD0001
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown export format."),
#pragma warning restore MSTD0001
    };
}
