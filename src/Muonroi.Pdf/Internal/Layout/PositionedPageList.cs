namespace Muonroi.Pdf.Internal.Layout;

internal sealed class PositionedPageList : IPositionedPageList
{
    public List<PositionedPage> Pages { get; } = new();
    internal bool HasPageCounters { get; set; }
    public int PageCount => Pages.Count;
    public IReadOnlyList<EmbeddedFontInfo> EmbeddedFonts { get; internal set; } = [];
    public IReadOnlyDictionary<string, DecodedImage> Images { get; internal set; } = new Dictionary<string, DecodedImage>();

    /// <summary>
    /// Always-on render diagnostics computed during layout/subsetting (currently
    /// <c>font.missing-glyph</c> warnings). Merged into
    /// <see cref="PdfRenderResult.Diagnostics"/> by the service, independent of
    /// <see cref="PdfRenderOptions.EnablePrintDiagnostics"/>.
    /// </summary>
    public IReadOnlyList<PolicyViolation> Diagnostics { get; internal set; } = [];

    /// <summary>Structured form of <see cref="Diagnostics"/> for deduped multi-page merging.</summary>
    internal IReadOnlyList<MissingGlyph> MissingGlyphs { get; set; } = [];
}
