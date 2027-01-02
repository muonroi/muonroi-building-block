// Public only as cross-package internal contract.
#pragma warning disable CS1591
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

    public OwnedDocument Document { get; }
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
                list.Add(new FontFaceDeclaration(family, weight, style, ParseUnicodeRanges(ff.UnicodeRange)));
            }
        }
        // Dedupe identical declarations but keep same-family slices that differ only by
        // unicode-range (record equality cannot see inside the ranges list).
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return list.Where(decl => seen.Add(
            $"{decl.Family}\u001f{(int)decl.Weight}\u001f{(int)decl.Style}\u001f" +
            (decl.UnicodeRanges is null ? "*" : string.Join(",", decl.UnicodeRanges)))).ToList();
    }

    // "U+0600-06FF, U+FE70-FEFF" -> ranges; unparseable items are dropped, and a descriptor
    // with no parseable item at all behaves as absent (CSS drops the invalid descriptor).
    private static IReadOnlyList<UnicodeRange>? ParseUnicodeRanges(string? descriptor)
    {
        if (string.IsNullOrWhiteSpace(descriptor))
            return null;
        var ranges = new List<UnicodeRange>();
        foreach (string item in descriptor.Split(','))
        {
            if (UnicodeRange.TryParse(item, out UnicodeRange range))
                ranges.Add(range);
        }
        return ranges.Count > 0 ? ranges : null;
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
