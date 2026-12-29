namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// One color-bitmap glyph extracted from a CBDT/CBLC font (Noto Color Emoji):
/// the PNG image plus its horizontal metrics in strike pixels, so the writer can
/// place it on the baseline at any font size.
/// </summary>
internal sealed record ColorGlyphImage(
    byte[] PngBytes,
    int WidthPx,
    int HeightPx,
    int BearingXPx,
    int BearingYPx,
    int StrikePpem);

/// <summary>
/// Pure-managed CBDT/CBLC reader: extracts per-glyph PNG bitmaps (CBDT formats
/// 17/18/19) from the largest strike of a color emoji font. PDF has no CBDT font
/// type, so color glyphs are embedded as image XObjects with alpha (SMask) and
/// /ActualText carrying the logical emoji sequence for extraction.
/// </summary>
internal static class CbdtColorGlyphs
{
    internal static bool IsColorBitmapFont(TrueTypeFontFace face) =>
        face.TryGetTable("CBDT", out _, out _) && face.TryGetTable("CBLC", out _, out _);

    /// <summary>
    /// Extracts bitmaps for the requested glyph ids. Glyphs without a bitmap in the
    /// chosen strike are absent from the result (caller falls back / warns).
    /// </summary>
    internal static IReadOnlyDictionary<ushort, ColorGlyphImage> Extract(
        TrueTypeFontFace face, IReadOnlyCollection<ushort> glyphIds)
    {
        var result = new Dictionary<ushort, ColorGlyphImage>();
        if (glyphIds.Count == 0 ||
            !face.TryGetTable("CBDT", out int cbdtOff, out _) ||
            !face.TryGetTable("CBLC", out int cblcOff, out _))
            return result;

        ReadOnlySpan<byte> font = face.Bytes.Span;
        int strikeCount = (int)SfntRead.U32(font, cblcOff + 4);
        int bestStrikeOff = -1;
        int bestPpem = -1;
        for (int s = 0; s < strikeCount; s++)
        {
            int strikeOff = cblcOff + 8 + s * 48;
            int ppemX = font.Length > strikeOff + 44 ? font[strikeOff + 44] : 0;
            if (ppemX > bestPpem)
            {
                bestPpem = ppemX;
                bestStrikeOff = strikeOff;
            }
        }
        if (bestStrikeOff < 0 || bestPpem <= 0)
            return result;

        int indexSubTableArrayOff = cblcOff + (int)SfntRead.U32(font, bestStrikeOff);
        int indexSubTableCount = (int)SfntRead.U32(font, bestStrikeOff + 8);

        foreach (ushort gid in glyphIds)
        {
            if (TryExtractGlyph(font, cbdtOff, cblcOff, indexSubTableArrayOff,
                    indexSubTableCount, gid, bestPpem, out ColorGlyphImage? image) &&
                image is not null)
                result[gid] = image;
        }
        return result;
    }

    private static bool TryExtractGlyph(ReadOnlySpan<byte> font, int cbdtOff, int cblcOff,
        int indexSubTableArrayOff, int indexSubTableCount, ushort gid, int ppem,
        out ColorGlyphImage? image)
    {
        image = null;
        for (int t = 0; t < indexSubTableCount; t++)
        {
            int recOff = indexSubTableArrayOff + t * 8;
            int firstGlyph = SfntRead.U16(font, recOff);
            int lastGlyph = SfntRead.U16(font, recOff + 2);
            if (gid < firstGlyph || gid > lastGlyph)
                continue;
            int subTableOff = indexSubTableArrayOff + (int)SfntRead.U32(font, recOff + 4);
            ushort indexFormat = SfntRead.U16(font, subTableOff);
            ushort imageFormat = SfntRead.U16(font, subTableOff + 2);
            int imageDataOff = cbdtOff + (int)SfntRead.U32(font, subTableOff + 4);
            int glyphIndex = gid - firstGlyph;

            int glyphDataOff = -1;
            int glyphDataLength = 0;
            switch (indexFormat)
            {
                case 1:
                {
                    int start = (int)SfntRead.U32(font, subTableOff + 8 + glyphIndex * 4);
                    int end = (int)SfntRead.U32(font, subTableOff + 8 + (glyphIndex + 1) * 4);
                    glyphDataOff = imageDataOff + start;
                    glyphDataLength = end - start;
                    break;
                }
                case 2:
                {
                    int imageSize = (int)SfntRead.U32(font, subTableOff + 8);
                    glyphDataOff = imageDataOff + glyphIndex * imageSize;
                    glyphDataLength = imageSize;
                    break;
                }
                case 3:
                {
                    int start = SfntRead.U16(font, subTableOff + 8 + glyphIndex * 2);
                    int end = SfntRead.U16(font, subTableOff + 8 + (glyphIndex + 1) * 2);
                    glyphDataOff = imageDataOff + start;
                    glyphDataLength = end - start;
                    break;
                }
                case 4:
                {
                    int numGlyphs = (int)SfntRead.U32(font, subTableOff + 8);
                    for (int k = 0; k < numGlyphs; k++)
                    {
                        int pairOff = subTableOff + 12 + k * 4;
                        if (SfntRead.U16(font, pairOff) != gid)
                            continue;
                        int start = SfntRead.U16(font, pairOff + 2);
                        int end = SfntRead.U16(font, pairOff + 6);
                        glyphDataOff = imageDataOff + start;
                        glyphDataLength = end - start;
                        break;
                    }
                    break;
                }
                case 5:
                {
                    int imageSize = (int)SfntRead.U32(font, subTableOff + 8);
                    int numGlyphs = (int)SfntRead.U32(font, subTableOff + 20);
                    for (int k = 0; k < numGlyphs; k++)
                    {
                        if (SfntRead.U16(font, subTableOff + 24 + k * 2) == gid)
                        {
                            glyphDataOff = imageDataOff + k * imageSize;
                            glyphDataLength = imageSize;
                            break;
                        }
                    }
                    break;
                }
            }
            if (glyphDataOff < 0 || glyphDataLength <= 0)
                return false;

            return TryReadGlyphData(font, glyphDataOff, glyphDataLength, imageFormat,
                ppem, out image);
        }
        return false;
    }

    private static bool TryReadGlyphData(ReadOnlySpan<byte> font, int offset, int length,
        ushort imageFormat, int ppem, out ColorGlyphImage? image)
    {
        image = null;
        // CBDT glyph formats: 17 = small metrics + PNG, 18 = big metrics + PNG,
        // 19 = PNG only (metrics from the strike). 1/2/5/6/7 are alpha-mask formats
        // used by monochrome bitmap fonts; not color emoji, reported as absent.
        int metricsSize = imageFormat switch { 17 => 5, 18 => 8, 19 => 0, _ => -1 };
        if (metricsSize < 0 || offset + metricsSize + 4 > font.Length)
            return false;

        int heightPx, widthPx, bearingXPx, bearingYPx;
        if (imageFormat == 17)
        {
            heightPx = font[offset];
            widthPx = font[offset + 1];
            bearingXPx = (sbyte)font[offset + 2];
            bearingYPx = (sbyte)font[offset + 3];
        }
        else if (imageFormat == 18)
        {
            heightPx = font[offset];
            widthPx = font[offset + 1];
            bearingXPx = (sbyte)font[offset + 2];
            bearingYPx = (sbyte)font[offset + 3];
        }
        else
        {
            widthPx = ppem;
            heightPx = ppem;
            bearingXPx = 0;
            bearingYPx = ppem;
        }

        int pngLength = (int)SfntRead.U32(font, offset + metricsSize);
        int pngOff = offset + metricsSize + 4;
        if (pngLength <= 0 || pngOff + pngLength > font.Length ||
            pngOff + pngLength > offset + length)
            return false;

        byte[] png = font.Slice(pngOff, pngLength).ToArray();
        // Prefer the PNG's own IHDR dimensions over the metrics copy.
        if (png.Length >= 24 && png[0] == 0x89 && png[1] == 0x50)
        {
            widthPx = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4));
            heightPx = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4));
        }
        if (widthPx <= 0 || heightPx <= 0)
            return false;

        image = new ColorGlyphImage(png, widthPx, heightPx, bearingXPx, bearingYPx, ppem);
        return true;
    }
}
