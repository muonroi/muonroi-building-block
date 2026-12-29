// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
using System.Collections.Concurrent;

namespace Muonroi.Pdf.Rasterizer.Internal;

/// <summary>
/// Minimal TrueType reader: cmap (formats 4/6/12), glyf outlines (simple and
/// composite), hmtx advances. CFF-flavored OpenType (OTTO) returns null from
/// <see cref="TryParse"/> so callers can fall back to a substitute font.
/// </summary>
internal sealed class TrueTypeFont
{
    private readonly byte[] _data;
    private readonly Dictionary<string, (int Offset, int Length)> _tables = new();
    private readonly Dictionary<int, int> _cmap = new();
    // Parsed glyph outlines, shared across renders for the static fallback
    // fonts. Cached PathBuilders are treated as immutable: painters only
    // transform (copy) them, never mutate.
    private readonly ConcurrentDictionary<int, PathBuilder?> _outlineCache = new();
    private readonly int[] _loca;
    private readonly ushort[] _advances;

    public int UnitsPerEm { get; }
    public int NumGlyphs { get; }

    private TrueTypeFont(byte[] data)
    {
        _data = data;
        int numTables = U16(4);
        for (int i = 0; i < numTables; i++)
        {
            int offset = 12 + i * 16;
            string tag = Encoding.Latin1.GetString(data, offset, 4);
            _tables[tag] = ((int)U32(offset + 8), (int)U32(offset + 12));
        }
        UnitsPerEm = _tables.TryGetValue("head", out var head) ? U16(head.Offset + 18) : 1000;
        int indexToLocFormat = _tables.TryGetValue("head", out var h2) ? S16(h2.Offset + 50) : 0;
        NumGlyphs = _tables.TryGetValue("maxp", out var maxp) ? U16(maxp.Offset + 4) : 0;
        _loca = new int[NumGlyphs + 1];
        if (_tables.TryGetValue("loca", out var loca))
        {
            for (int i = 0; i <= NumGlyphs; i++)
                _loca[i] = indexToLocFormat == 0
                    ? U16(loca.Offset + i * 2) * 2
                    : (int)U32(loca.Offset + i * 4);
        }
        _advances = new ushort[Math.Max(NumGlyphs, 1)];
        if (_tables.TryGetValue("hhea", out var hhea)
            && _tables.TryGetValue("hmtx", out var hmtx))
        {
            int numH = U16(hhea.Offset + 34);
            ushort last = 0;
            for (int i = 0; i < NumGlyphs; i++)
            {
                if (i < numH) last = U16(hmtx.Offset + i * 4);
                _advances[i] = last;
            }
        }
        ParseCmap();
    }

    public static TrueTypeFont? TryParse(byte[] data)
    {
        if (data.Length < 12) return null;
        // TrueType Collection: use first font offset.
        if (data.AsSpan(0, 4).SequenceEqual("ttcf"u8))
        {
            if (data.Length < 16) return null;
            int offset = (int)((uint)(data[12] << 24 | data[13] << 16 | data[14] << 8 | data[15]));
            if (offset <= 0 || offset >= data.Length) return null;
            data = data.AsSpan(offset).ToArray();
        }
        uint version = (uint)(data[0] << 24 | data[1] << 16 | data[2] << 8 | data[3]);
        bool isTtf = version == 0x00010000 || data.AsSpan(0, 4).SequenceEqual("true"u8);
        if (!isTtf) return null; // OTTO/CFF and others: caller falls back
        try { return new TrueTypeFont(data); }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public int GlyphForCodepoint(int codepoint) =>
        _cmap.TryGetValue(codepoint, out int gid) ? gid : 0;

    public double AdvanceWidth1000(int gid) =>
        gid >= 0 && gid < _advances.Length && UnitsPerEm > 0
            ? _advances[gid] * 1000.0 / UnitsPerEm : 500;

    /// <summary>Glyph outline in font units (y up), or null for empty glyphs (space).</summary>
    public PathBuilder? GlyphOutline(int gid) => GlyphOutline(gid, depth: 0);

    private PathBuilder? GlyphOutline(int gid, int depth)
    {
        if (depth > 4 || gid < 0 || gid >= NumGlyphs) return null;
        if (_outlineCache.TryGetValue(gid, out PathBuilder? cached)) return cached;
        PathBuilder? outline = ComputeOutline(gid, depth);
        _outlineCache.TryAdd(gid, outline);
        return outline;
    }

    private PathBuilder? ComputeOutline(int gid, int depth)
    {
        if (!_tables.TryGetValue("glyf", out var glyf)) return null;
        int start = _loca[gid], end = _loca[gid + 1];
        if (end <= start) return null;
        int offset = glyf.Offset + start;
        short contours = S16(offset);
        if (contours >= 0) return SimpleOutline(offset, contours);
        return CompositeOutline(offset, depth);
    }

    private PathBuilder SimpleOutline(int offset, int contourCount)
    {
        int pos = offset + 10;
        var endPoints = new int[contourCount];
        for (int i = 0; i < contourCount; i++) { endPoints[i] = U16(pos); pos += 2; }
        int instructionLength = U16(pos); pos += 2 + instructionLength;
        int pointCount = contourCount == 0 ? 0 : endPoints[^1] + 1;
        var flags = new byte[pointCount];
        for (int i = 0; i < pointCount; i++)
        {
            byte flag = _data[pos++];
            flags[i] = flag;
            if ((flag & 0x08) != 0)
            {
                int repeat = _data[pos++];
                for (int r = 0; r < repeat && i + 1 < pointCount; r++) flags[++i] = flag;
            }
        }
        var xs = new int[pointCount];
        int x = 0;
        for (int i = 0; i < pointCount; i++)
        {
            byte flag = flags[i];
            if ((flag & 0x02) != 0)
            {
                int dx = _data[pos++];
                x += (flag & 0x10) != 0 ? dx : -dx;
            }
            else if ((flag & 0x10) == 0)
            {
                x += S16(pos); pos += 2;
            }
            xs[i] = x;
        }
        var ys = new int[pointCount];
        int y = 0;
        for (int i = 0; i < pointCount; i++)
        {
            byte flag = flags[i];
            if ((flag & 0x04) != 0)
            {
                int dy = _data[pos++];
                y += (flag & 0x20) != 0 ? dy : -dy;
            }
            else if ((flag & 0x20) == 0)
            {
                y += S16(pos); pos += 2;
            }
            ys[i] = y;
        }
        var path = new PathBuilder();
        int contourStart = 0;
        foreach (int contourEnd in endPoints)
        {
            AddContour(path, xs, ys, flags, contourStart, contourEnd);
            contourStart = contourEnd + 1;
        }
        return path;
    }

    private static void AddContour(PathBuilder path, int[] xs, int[] ys, byte[] flags,
        int start, int end)
    {
        int count = end - start + 1;
        if (count < 2) return;
        // Expand with implied on-curve midpoints between consecutive off-curve points.
        var points = new List<(double X, double Y, bool On)>();
        for (int i = 0; i < count; i++)
        {
            int idx = start + i;
            points.Add((xs[idx], ys[idx], (flags[idx] & 0x01) != 0));
            int next = start + (i + 1) % count;
            if ((flags[idx] & 0x01) == 0 && (flags[next] & 0x01) == 0)
                points.Add(((xs[idx] + xs[next]) / 2.0, (ys[idx] + ys[next]) / 2.0, true));
        }
        int firstOn = points.FindIndex(p => p.On);
        if (firstOn < 0) return;
        var rotated = points.Skip(firstOn).Concat(points.Take(firstOn)).ToList();
        path.MoveTo(rotated[0].X, rotated[0].Y);
        int i2 = 1;
        while (i2 < rotated.Count)
        {
            if (rotated[i2].On)
            {
                path.LineTo(rotated[i2].X, rotated[i2].Y);
                i2++;
            }
            else
            {
                (double cx, double cy, _) = rotated[i2];
                (double ex, double ey, _) = rotated[(i2 + 1) % rotated.Count];
                path.QuadTo(cx, cy, ex, ey);
                i2 += 2;
            }
        }
        path.Close();
    }

    private PathBuilder CompositeOutline(int offset, int depth)
    {
        var result = new PathBuilder();
        int pos = offset + 10;
        bool more = true;
        while (more && pos + 4 <= _data.Length)
        {
            int flags = U16(pos);
            int componentGid = U16(pos + 2);
            pos += 4;
            double dx, dy;
            if ((flags & 0x0001) != 0) { dx = S16(pos); dy = S16(pos + 2); pos += 4; }
            else { dx = (sbyte)_data[pos]; dy = (sbyte)_data[pos + 1]; pos += 2; }
            double scaleX = 1, scaleY = 1, scale01 = 0, scale10 = 0;
            if ((flags & 0x0008) != 0) { scaleX = scaleY = F2Dot14(pos); pos += 2; }
            else if ((flags & 0x0040) != 0) { scaleX = F2Dot14(pos); scaleY = F2Dot14(pos + 2); pos += 4; }
            else if ((flags & 0x0080) != 0)
            {
                scaleX = F2Dot14(pos); scale01 = F2Dot14(pos + 2);
                scale10 = F2Dot14(pos + 4); scaleY = F2Dot14(pos + 6);
                pos += 8;
            }
            // Point-matching (ARGS_ARE_XY_VALUES clear) is approximated as zero offset.
            if ((flags & 0x0002) == 0) { dx = 0; dy = 0; }
            PathBuilder? component = GlyphOutline(componentGid, depth + 1);
            if (component is not null)
            {
                var matrix = new Matrix(scaleX, scale10, scale01, scaleY, dx, dy);
                PathBuilder transformed = component.Transformed(matrix);
                for (int i = 0; i < transformed.Subpaths.Count; i++)
                    result.AddSubpath(transformed.Subpaths[i], transformed.Closed[i]);
            }
            more = (flags & 0x0020) != 0;
        }
        return result;
    }

    private void ParseCmap()
    {
        if (!_tables.TryGetValue("cmap", out var cmap)) return;
        int numTables = U16(cmap.Offset + 2);
        int bestOffset = -1, bestScore = -1;
        for (int i = 0; i < numTables; i++)
        {
            int record = cmap.Offset + 4 + i * 8;
            int platform = U16(record);
            int encoding = U16(record + 2);
            int subOffset = cmap.Offset + (int)U32(record + 4);
            if (subOffset + 2 > _data.Length) continue;
            int format = U16(subOffset);
            int score = (platform, encoding, format) switch
            {
                (3, 10, 12) => 100,
                (0, _, 12) => 90,
                (3, 1, 4) => 80,
                (0, _, 4) => 70,
                (_, _, 12) => 60,
                (_, _, 4) => 50,
                (_, _, 6) => 40,
                _ => -1,
            };
            if (score > bestScore) { bestScore = score; bestOffset = subOffset; }
        }
        if (bestOffset < 0) return;
        int fmt = U16(bestOffset);
        if (fmt == 4) ParseCmap4(bestOffset);
        else if (fmt == 6) ParseCmap6(bestOffset);
        else if (fmt == 12) ParseCmap12(bestOffset);
    }

    private void ParseCmap4(int offset)
    {
        int segCount = U16(offset + 6) / 2;
        int endCodes = offset + 14;
        int startCodes = endCodes + segCount * 2 + 2;
        int idDeltas = startCodes + segCount * 2;
        int idRangeOffsets = idDeltas + segCount * 2;
        for (int seg = 0; seg < segCount; seg++)
        {
            int end = U16(endCodes + seg * 2);
            int start = U16(startCodes + seg * 2);
            int delta = S16(idDeltas + seg * 2);
            int rangeOffset = U16(idRangeOffsets + seg * 2);
            if (start == 0xFFFF) continue;
            for (int code = start; code <= end && code < 0x10000; code++)
            {
                int gid;
                if (rangeOffset == 0)
                {
                    gid = (code + delta) & 0xFFFF;
                }
                else
                {
                    int glyphIndexOffset = idRangeOffsets + seg * 2 + rangeOffset
                        + (code - start) * 2;
                    if (glyphIndexOffset + 2 > _data.Length) continue;
                    gid = U16(glyphIndexOffset);
                    if (gid != 0) gid = (gid + delta) & 0xFFFF;
                }
                if (gid != 0) _cmap[code] = gid;
            }
        }
    }

    private void ParseCmap6(int offset)
    {
        int first = U16(offset + 6);
        int count = U16(offset + 8);
        for (int i = 0; i < count; i++)
        {
            int gid = U16(offset + 10 + i * 2);
            if (gid != 0) _cmap[first + i] = gid;
        }
    }

    private void ParseCmap12(int offset)
    {
        uint groups = U32(offset + 12);
        for (uint g = 0; g < groups && g < 100_000; g++)
        {
            int groupOffset = offset + 16 + (int)g * 12;
            uint start = U32(groupOffset);
            uint end = U32(groupOffset + 4);
            uint startGid = U32(groupOffset + 8);
            for (uint code = start; code <= end && code - start < 0x110000; code++)
                _cmap[(int)code] = (int)(startGid + (code - start));
        }
    }

    private ushort U16(int offset) =>
        offset + 2 <= _data.Length
            ? (ushort)(_data[offset] << 8 | _data[offset + 1]) : (ushort)0;
    private short S16(int offset) => (short)U16(offset);
    private uint U32(int offset) =>
        offset + 4 <= _data.Length
            ? (uint)(_data[offset] << 24 | _data[offset + 1] << 16
                     | _data[offset + 2] << 8 | _data[offset + 3]) : 0;
    private double F2Dot14(int offset) => S16(offset) / 16384.0;
}
