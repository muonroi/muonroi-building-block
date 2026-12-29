namespace Muonroi.Pdf.Internal.Layout;

internal sealed class PositionedElement
{
    public Rect Position { get; set; }
    public BoxNode Source { get; set; } = null!;
    public int PageIndex { get; set; }

    /// <summary>
    /// The word/segment text that should be rendered at this position.
    /// For inline boxes that were word-split by InlineLayoutEngine, this is the individual word,
    /// NOT the full source box text. The writer MUST use this field (when non-null) instead of
    /// InlineBox.Text to avoid drawing the full line at every word position.
    /// </summary>
    public string? RenderedText { get; set; }

    /// <summary>
    /// Font family this segment resolved to during fallback itemization, when it differs from
    /// (or confirms) the source box's first stack family. A word whose codepoints are covered
    /// by different families is split into one element per family run, each carrying its
    /// resolved family here. Null means "use <see cref="Boxes.InlineBox.FontFamily"/>".
    /// Glyph collection, subsetting, diagnostics and the writer all key by
    /// <see cref="ResolvedFontFamily"/>.
    /// </summary>
    public string? FontFamily { get; set; }

    /// <summary>
    /// Shared line baseline (continuous body-space Y) for inline text runs, set by
    /// InlineLayoutEngine. Runs of one line share it exactly even when fallback
    /// faces give them different tops, so pagination can order a mixed-script
    /// line by (baseline, X) — reading order — instead of scrambling it by top.
    /// NaN for non-text elements.
    /// </summary>
    public float BaselineY { get; set; } = float.NaN;

    /// <summary>
    /// Synthetic-bold override for this segment (native-style binding clears it when the
    /// resolved face is already bold, per segment rather than per shared box). Null = box value.
    /// </summary>
    public bool? Bold { get; set; }

    /// <summary>Synthetic-italic override for this segment. Null = box value.</summary>
    public bool? Italic { get; set; }

    /// <summary>The family this element renders/collects/subsets under.</summary>
    internal string ResolvedFontFamily(Boxes.InlineBox inline) => FontFamily ?? inline.FontFamily;
}
