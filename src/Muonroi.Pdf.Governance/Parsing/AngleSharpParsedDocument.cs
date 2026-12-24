namespace Muonroi.Pdf.Governance.Parsing;

internal sealed class AngleSharpParsedDocument : IParsedDocument
{
    internal OwnedDocument Document { get; }
    internal long SourceHtmlBytes { get; }

    internal AngleSharpParsedDocument(OwnedDocument document, long sourceHtmlBytes)
    {
        Document = document;
        SourceHtmlBytes = sourceHtmlBytes;
    }
}
