// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
namespace Muonroi.Pdf.Governance.Parsing;

[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]

public sealed class AngleSharpParsedDocument : IParsedDocument
{
    public OwnedDocument Document { get; }
    internal long SourceHtmlBytes { get; }

    public AngleSharpParsedDocument(OwnedDocument document, long sourceHtmlBytes)
    {
        Document = document;
        SourceHtmlBytes = sourceHtmlBytes;
    }
}
