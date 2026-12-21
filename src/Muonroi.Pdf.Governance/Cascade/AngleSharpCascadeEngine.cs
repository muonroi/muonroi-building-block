namespace Muonroi.Pdf.Governance.Cascade;

/// <summary>
/// Pure-managed implementation of <see cref="ICssCascadeEngine"/> (zero third-party dependencies).
/// Applies an optional user stylesheet and returns a styled document with the owned CSS cascade.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "Standalone OSS package — uses idiomatic .NET ArgumentException with zero Muonroi.Core dependency.")]
public sealed class OwnedCssCascadeEngine : ICssCascadeEngine
{
    /// <inheritdoc />
    public ValueTask<IStyledDocument> CascadeAsync(IParsedDocument doc, string? userStyleSheet, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (doc is not AngleSharpParsedDocument parsedDoc)
        {
            throw new ArgumentException(
                "Expected parsed document produced by OwnedHtmlParser / AngleSharpHtmlParser",
                nameof(doc));
        }

        if (!string.IsNullOrEmpty(userStyleSheet))
        {
            parsedDoc.Document.AppendUserStyleSheet(userStyleSheet);
        }

        return ValueTask.FromResult<IStyledDocument>(
            new AngleSharpStyledDocument(parsedDoc.Document, parsedDoc.SourceHtmlBytes));
    }
}

/// <summary>
/// Backward-compatible alias for <see cref="OwnedCssCascadeEngine"/> (zero third-party dependencies).
/// </summary>
public sealed class AngleSharpCascadeEngine : ICssCascadeEngine
{
    private static readonly OwnedCssCascadeEngine Inner = new();

    /// <inheritdoc />
    public ValueTask<IStyledDocument> CascadeAsync(IParsedDocument doc, string? userStyleSheet, CancellationToken ct = default) =>
        Inner.CascadeAsync(doc, userStyleSheet, ct);
}
