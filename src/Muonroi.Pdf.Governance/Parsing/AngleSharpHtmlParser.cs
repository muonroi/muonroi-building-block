namespace Muonroi.Pdf.Governance.Parsing;

/// <summary>
/// Pure-managed HTML5-subset implementation of <see cref="IHtmlParser"/> (zero third-party dependencies).
/// Parses an HTML string into an owned DOM and enforces structural limits (HTML size, element count,
/// DOM depth).
/// </summary>
public sealed class OwnedHtmlParser : IHtmlParser
{
    /// <inheritdoc />
    public ValueTask<IParsedDocument> ParseAsync(string html, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        OwnedDocument document = OwnedHtmlDocumentParser.Parse(html);
        return ValueTask.FromResult<IParsedDocument>(
            new AngleSharpParsedDocument(document, (long)html.Length * 2));
    }
}

/// <summary>
/// Backward-compatible alias for <see cref="OwnedHtmlParser"/> (backed by the zero-dependency
/// pure-managed HTML parser — AngleSharp is no longer referenced).
/// </summary>
public sealed class AngleSharpHtmlParser : IHtmlParser
{
    private static readonly OwnedHtmlParser Inner = new();

    /// <inheritdoc />
    public ValueTask<IParsedDocument> ParseAsync(string html, CancellationToken ct = default) =>
        Inner.ParseAsync(html, ct);
}
