namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Pure-managed TrueType <c>kern</c> table parser supporting Format 0 horizontal kerning
/// subtables in both Microsoft/OpenType (version 0) and Apple AAT (version 1.0) layouts.
/// Thread-safe and immutable after construction.
/// </summary>
internal sealed class TrueTypeKerningTable
{
    private readonly Dictionary<uint, short> _pairs;

    /// <summary>Total number of parsed horizontal kerning pairs.</summary>
    internal int PairCount => _pairs.Count;

    private TrueTypeKerningTable(Dictionary<uint, short> pairs) => _pairs = pairs;

    /// <summary>
    /// Attempts to parse a TrueType <c>kern</c> table at <paramref name="kernOffset"/> with length
    /// <paramref name="kernLength"/>. Returns <see langword="null"/> if the table is truncated,
    /// unsupported, or contains no Format 0 horizontal kerning pairs.
    /// </summary>
    internal static TrueTypeKerningTable? TryParse(ReadOnlySpan<byte> fontBytes, int kernOffset, int kernLength)
    {
        if (kernOffset < 0 || kernLength < 4 || kernOffset > fontBytes.Length || kernLength > fontBytes.Length - kernOffset)
            return null;

        ReadOnlySpan<byte> table = fontBytes.Slice(kernOffset, kernLength);
        ushort versionHigh = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(0, 2));

        Dictionary<uint, short>? pairs = null;

        if (versionHigh == 0)
        {
            // Microsoft / OpenType kern table header: uint16 version (0), uint16 nTables.
            ushort nTables = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(2, 2));
            int pos = 4;

            for (int t = 0; t < nTables; t++)
            {
                if (pos + 6 > table.Length)
                    break;

                ushort subLength = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 2, 2));
                ushort coverage = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 4, 2));
                if (subLength < 6)
                    break;

                int subEnd = Math.Min(pos + subLength, table.Length);
                bool isHorizontal = (coverage & 0x0001) != 0;
                bool isMinimum = (coverage & 0x0002) != 0;
                bool isCrossStream = (coverage & 0x0004) != 0;
                bool isOverride = (coverage & 0x0008) != 0;
                int format = (coverage >> 8) & 0xFF;

                if (format == 0 && isHorizontal && !isMinimum && !isCrossStream)
                {
                    ParseFormat0Body(table, pos + 6, subEnd, isOverride, ref pairs);
                }

                pos += subLength;
            }
        }
        else if (table.Length >= 8 && BinaryPrimitives.ReadUInt32BigEndian(table.Slice(0, 4)) == 0x00010000u)
        {
            // Apple AAT kern table header: uint32 version (0x00010000), uint32 nTables.
            uint nTables = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(4, 4));
            int pos = 8;

            for (uint t = 0; t < nTables; t++)
            {
                if (pos + 8 > table.Length)
                    break;

                uint subLength = BinaryPrimitives.ReadUInt32BigEndian(table.Slice(pos, 4));
                ushort coverage = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(pos + 4, 2));
                if (subLength < 8 || subLength > (uint)(table.Length - pos))
                    break;

                int subEnd = pos + (int)subLength;
                bool isVertical = (coverage & 0x8000) != 0;
                bool isCrossStream = (coverage & 0x4000) != 0;
                bool isVariation = (coverage & 0x2000) != 0;
                int format = coverage & 0x00FF;

                if (format == 0 && !isVertical && !isCrossStream && !isVariation)
                {
                    ParseFormat0Body(table, pos + 8, subEnd, isOverride: false, ref pairs);
                }

                pos = subEnd;
            }
        }
        else
        {
            return null;
        }

        return pairs is { Count: > 0 } ? new TrueTypeKerningTable(pairs) : null;
    }

    /// <summary>
    /// Returns the horizontal kerning adjustment in font design units (FUnits) for the glyph pair
    /// (<paramref name="leftGid"/>, <paramref name="rightGid"/>), or <c>0</c> if no kerning pair exists.
    /// </summary>
    internal short GetAdjustmentFUnits(ushort leftGid, ushort rightGid)
    {
        uint key = ((uint)leftGid << 16) | rightGid;
        return _pairs.TryGetValue(key, out short value) ? value : (short)0;
    }

    private static void ParseFormat0Body(
        ReadOnlySpan<byte> table,
        int bodyStart,
        int subEnd,
        bool isOverride,
        ref Dictionary<uint, short>? pairs)
    {
        // Format 0 body: uint16 nPairs, uint16 searchRange, uint16 entrySelector, uint16 rangeShift,
        // followed by nPairs * 6-byte entries (uint16 left, uint16 right, int16 value).
        if (bodyStart + 8 > subEnd)
            return;

        ushort nPairs = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(bodyStart, 2));
        int entriesStart = bodyStart + 8;
        int availablePairs = (subEnd - entriesStart) / 6;
        int count = Math.Min((int)nPairs, availablePairs);
        if (count <= 0)
            return;

        pairs ??= new Dictionary<uint, short>(count);

        for (int i = 0; i < count; i++)
        {
            int entryOff = entriesStart + i * 6;
            ushort left = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(entryOff, 2));
            ushort right = BinaryPrimitives.ReadUInt16BigEndian(table.Slice(entryOff + 2, 2));
            short value = BinaryPrimitives.ReadInt16BigEndian(table.Slice(entryOff + 4, 2));

            uint key = ((uint)left << 16) | right;
            if (isOverride || !pairs.TryGetValue(key, out short existing))
            {
                pairs[key] = value;
            }
            else
            {
                int sum = existing + value;
                pairs[key] = (short)Math.Clamp(sum, short.MinValue, short.MaxValue);
            }
        }
    }
}
