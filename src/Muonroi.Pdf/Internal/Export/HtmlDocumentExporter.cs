using Muonroi.Pdf.Export;
using Muonroi.Pdf.Governance.Dom;

namespace Muonroi.Pdf.Internal.Export;

/// <summary>
/// Default <see cref="IDocumentExporter"/>: parses HTML with the same owned parser
/// as the PDF engine, extracts the shared document model, then writes .xlsx/.docx.
/// </summary>
internal sealed class HtmlDocumentExporter : IDocumentExporter
{
    private readonly IHtmlParser _parser;

    internal HtmlDocumentExporter(IHtmlParser? parser = null) =>
        _parser = parser ?? new OwnedHtmlParser();

    public async Task<DocumentExportResult> ExportAsync(
        string html,
        DocumentExportFormat format,
        Stream destination,
        DocumentExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
        {
#pragma warning disable MSTD0001 // PdfException hierarchy predates MException (same as rest of Muonroi.Pdf)
            throw new PdfFormatException("EXPORT-DESTINATION", "Destination stream is not writable.");
#pragma warning restore MSTD0001
        }

        var stopwatch = Stopwatch.StartNew();
        IParsedDocument parsed = await _parser.ParseAsync(html, cancellationToken).ConfigureAwait(false);
        if (parsed is not AngleSharpParsedDocument owned)
        {
#pragma warning disable MSTD0001 // PdfException hierarchy predates MException (same as rest of Muonroi.Pdf)
            throw new PdfFormatException(
                "EXPORT-PARSER", "Document export requires the owned HTML parser (OwnedHtmlParser).");
#pragma warning restore MSTD0001
        }

        DocumentModel model = HtmlDocumentModelBuilder.Build(owned.Document);
        DocumentExportOptions effective = options ?? new DocumentExportOptions();

        var counting = new CountingStream(destination);
        cancellationToken.ThrowIfCancellationRequested();
        switch (format)
        {
            case DocumentExportFormat.Xlsx:
                XlsxExporter.Write(model, effective, counting);
                break;
            case DocumentExportFormat.Docx:
                DocxExporter.Write(model, effective, counting);
                break;
            default:
#pragma warning disable MSTD0001 // caller bug: unknown enum value
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown export format.");
#pragma warning restore MSTD0001
        }
        await counting.FlushAsync(cancellationToken).ConfigureAwait(false);
        stopwatch.Stop();

        return new DocumentExportResult(
            format, counting.BytesWritten, model.TableCount, model.DataRowCount, stopwatch.Elapsed);
    }

    public async Task<(byte[] Bytes, DocumentExportResult Metadata)> ExportToBytesAsync(
        string html,
        DocumentExportFormat format,
        DocumentExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        DocumentExportResult result = await ExportAsync(html, format, buffer, options, cancellationToken)
            .ConfigureAwait(false);
        return (buffer.ToArray(), result);
    }

    /// <summary>Write-only pass-through that counts bytes (destination may be non-seekable).</summary>
#pragma warning disable MSTD0001 // Stream contract requires NotSupportedException for unsupported members
    private sealed class CountingStream(Stream inner) : Stream
    {
        internal long BytesWritten { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => BytesWritten;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            BytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            BytesWritten += buffer.Length;
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            BytesWritten += buffer.Length;
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) =>
            inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
#pragma warning restore MSTD0001
}
