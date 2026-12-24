using PdfFontStyle = Muonroi.Pdf.Abstractions.FontStyle;
using PdfFontWeight = Muonroi.Pdf.Abstractions.FontWeight;

namespace Muonroi.Pdf.Governance.Cascade;

internal sealed class AngleSharpStyledDocument : IStyledDocument, IPdfDocumentContext
{
    private readonly int _elementCount;
    private readonly int _maxDepth;
    private readonly long _totalStylesheetBytes;
    private readonly long _sourceHtmlBytes;
    private readonly IReadOnlyList<FontFaceDeclaration> _fontFaces;

    internal AngleSharpStyledDocument(OwnedDocument document, long sourceHtmlBytes)
    {
        Document = document;
        _elementCount = document.AllElements.Count;
        _maxDepth = document.MaxDepth;
        _totalStylesheetBytes = ComputeTotalStylesheetBytes(document);
        _sourceHtmlBytes = sourceHtmlBytes;

        RuleSet = CssRuleSet.FromDocument(document);
        Resolver = new CascadeResolver(RuleSet);
        Root = new OwnedStyledNode(
            document.DocumentElement,
            Resolver,
            parentResolved: null);

        PageRule = AngleSharpPageRule.TryExtract(document);
        _fontFaces = ExtractFontFaces(document);
    }

    internal OwnedDocument Document { get; }
    internal CssRuleSet RuleSet { get; }
    internal CascadeResolver Resolver { get; }

    public IStyledNode Root { get; }
    public IPageRule? PageRule { get; }
    public IReadOnlyList<FontFaceDeclaration> FontFaces => _fontFaces;

    int IPdfDocumentContext.ElementCount => _elementCount;
    int IPdfDocumentContext.MaxDepth => _maxDepth;
    long IPdfDocumentContext.TotalStylesheetBytes => _totalStylesheetBytes;
    long IPdfDocumentContext.SourceHtmlBytes => _sourceHtmlBytes;

    private static long ComputeTotalStylesheetBytes(OwnedDocument document)
    {
        long total = 0;
        foreach (OwnedStyleSheet sheet in document.StyleSheets)
            total += Encoding.UTF8.GetByteCount(sheet.RawCss);
        return total;
    }

    private static IReadOnlyList<FontFaceDeclaration> ExtractFontFaces(OwnedDocument document)
    {
        var list = new List<FontFaceDeclaration>();
        foreach (OwnedStyleSheet sheet in document.StyleSheets)
        {
            foreach (OwnedCssRule rule in sheet.Rules)
            {
                if (rule is not OwnedFontFaceRule ff)
                    continue;

                string family = ff.Family.Trim('\'', '"');
                PdfFontWeight weight = ParseFontWeight(ff.Weight);
                PdfFontStyle style = ParseFontStyle(ff.Style);
                list.Add(new FontFaceDeclaration(family, weight, style));
            }
        }
        return list.Distinct().ToList();
    }

    private static PdfFontWeight ParseFontWeight(string? weight)
    {
        if (string.IsNullOrEmpty(weight) || weight == "normal")
            return PdfFontWeight.Normal;
        if (weight == "bold")
            return PdfFontWeight.Bold;
        if (int.TryParse(weight, out int value) && Enum.IsDefined(typeof(PdfFontWeight), value))
            return (PdfFontWeight)value;
        return PdfFontWeight.Normal;
    }

    private static PdfFontStyle ParseFontStyle(string? style) =>
        style switch
        {
            "italic" => PdfFontStyle.Italic,
            "oblique" => PdfFontStyle.Oblique,
            _ => PdfFontStyle.Normal
        };
}
