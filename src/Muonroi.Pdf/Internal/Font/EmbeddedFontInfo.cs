namespace Muonroi.Pdf.Internal.Font;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

internal sealed record EmbeddedFontInfo(
    string Family,
    FontWeight Weight,
    FontStyle Style,
    ReadOnlyMemory<byte> SubsetBytes,
    IReadOnlySet<int> UsedCodepoints,
    IReadOnlyDictionary<ushort, ushort> OldToNewGid,
    IReadOnlyList<ushort> SortedGids,
    IReadOnlyDictionary<int, ushort> CpToNewGid)
{
    /// <summary>Original (pre-subset) font bytes. The writer re-shapes complex text
    /// with this face so emitted glyph ids match the subset built from the same
    /// shaping in glyph collection. Empty for synthetic/test fonts.</summary>
    public ReadOnlyMemory<byte> SourceBytes { get; init; }

    /// <summary>Shaped glyph id (pre-subset) → logical codepoints it stands for,
    /// for ToUnicode: ligatures expand to their sequence, decomposition components
    /// map to nothing. Null when no shaped glyphs were collected.</summary>
    public IReadOnlyDictionary<ushort, int[]>? GlyphLogicalMap { get; init; }

    /// <summary>CBDT color-bitmap glyphs by pre-subset glyph id. When non-null the
    /// family renders as image XObjects with /ActualText, not as a CID font.</summary>
    public IReadOnlyDictionary<ushort, ColorGlyphImage>? ColorGlyphs { get; init; }

    public bool IsColorBitmapFont => ColorGlyphs is not null;

    /// <summary>
    /// Backward-compat constructor for callers that don't have GID mapping data
    /// (e.g. test helpers that create EmbeddedFontInfo directly without going through FontPipeline).
    /// OldToNewGid, SortedGids, and CpToNewGid will be empty.
    /// </summary>
    public EmbeddedFontInfo(
        string family,
        FontWeight weight,
        FontStyle style,
        ReadOnlyMemory<byte> subsetBytes,
        IReadOnlySet<int> usedCodepoints)
        : this(family, weight, style, subsetBytes, usedCodepoints,
               new Dictionary<ushort, ushort>(), Array.Empty<ushort>(),
               new Dictionary<int, ushort>())
    {
    }
}
