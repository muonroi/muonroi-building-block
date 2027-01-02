namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Result of a TrueType font subset operation. Contains the subset bytes plus the GID mapping
/// computed during subsetting, which Plan 02 (CID font embedding) needs to emit /W arrays and
/// 2-byte GID content streams without a redundant cmap parse.
/// </summary>
/// <param name="SubsetBytes">The subset TTF bytes.</param>
/// <param name="OldToNewGid">Maps original GID → renumbered GID in the subset font.</param>
/// <param name="SortedGids">Renumbered GIDs in ascending order (for /W array generation).</param>
/// <param name="CpToNewGid">
/// Authoritative codepoint → new GID mapping built at subsetting time.
/// The writer uses this directly to emit 2-byte GID hex strings; no post-hoc cmap parse needed.
/// </param>
internal sealed record FontSubsetResult(
    ReadOnlyMemory<byte> SubsetBytes,
    IReadOnlyDictionary<ushort, ushort> OldToNewGid,
    IReadOnlyList<ushort> SortedGids,
    IReadOnlyDictionary<int, ushort> CpToNewGid);

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
internal sealed class TrueTypeFontSubsetter
{
    private const uint SfntVersionTTF  = 0x00010000u;
    private const uint SfntVersionCFF  = 0x4F54544Fu; // 'OTTO'
    private const uint SfntVersionWOFF  = 0x774F4646u; // 'wOFF'
    private const uint SfntVersionWOFF2 = 0x774F4632u; // 'wOF2'

    /// <summary>Subsets a TrueType font to the used codepoints (plus .notdef and composite closure).</summary>
    /// <param name="fontBytes">Source TTF bytes.</param>
    /// <param name="usedCodepoints">Codepoints to retain.</param>
    /// <param name="stripHintingAndName">
    /// When true (signature-appearance fonts, rendered at stamp size where
    /// hinting is invisible), drop the <c>name</c>/<c>cvt </c>/<c>fpgm</c>/<c>prep</c>
    /// tables and strip per-glyph TrueType instructions. Liberation Sans carries
    /// ~6.5 KB of those tables plus instruction-heavy glyphs, which otherwise
    /// dominates a small appearance subset. Outlines/metrics are untouched, so
    /// Vietnamese diacritics render identically (unhinted).
    /// </param>
    /// <param name="extraGlyphIds">Shaped glyph ids (ligatures, contextual forms)
    /// to retain in addition to the glyphs the used codepoints map to.</param>
    internal FontSubsetResult Subset(
        ReadOnlyMemory<byte> fontBytes, IReadOnlySet<int> usedCodepoints,
        bool stripHintingAndName = false,
        IReadOnlySet<ushort>? extraGlyphIds = null)
    {
        if (fontBytes.Length < 12)
            throw new PdfFormatException("FONT-FORMAT", "Font too short to parse sfntVersion");

        uint sfntVersion = BinaryPrimitives.ReadUInt32BigEndian(fontBytes.Span);

        // OTF-CFF (PostScript outlines): never pass through — would produce a corrupted GID map
        if (sfntVersion == SfntVersionCFF)
            throw new PdfFormatException("FONT-OTF-CFF",
                "OTF font with CFF/PostScript outlines (sfntVersion=0x4F54544F) is not supported. " +
                "Convert the font to TrueType outlines (.ttf with sfntVersion=0x00010000) before embedding, " +
                "or use a TTF variant of the same typeface.");

        // WOFF/WOFF2 web fonts: must be converted to TTF before embedding
        if (sfntVersion == SfntVersionWOFF || sfntVersion == SfntVersionWOFF2)
            throw new PdfFormatException("FONT-WOFF",
                "WOFF/WOFF2 web fonts are not supported. Convert to a TrueType (.ttf) font before embedding.");

        if (sfntVersion != SfntVersionTTF)
            throw new PdfFormatException("FONT-FORMAT",
                $"Unrecognized font format (sfntVersion: 0x{sfntVersion:X8})");

        // --- Step 2: Parse Table Directory ---
        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(fontBytes.Span.Slice(4, 2));
        if (numTables < 1 || numTables > 100)
            throw new PdfFormatException("FONT-FORMAT", $"numTables out of range: {numTables}");

        var tables = new Dictionary<string, (uint offset, uint length)>(StringComparer.Ordinal);
        for (int i = 0; i < numTables; i++)
        {
            int rec = 12 + i * 16;
            if (rec + 16 > fontBytes.Length)
                throw new PdfFormatException("FONT-FORMAT", "Table directory extends beyond font bounds");

            string tag = Encoding.ASCII.GetString(fontBytes.Span.Slice(rec, 4));
            uint tOffset = BinaryPrimitives.ReadUInt32BigEndian(fontBytes.Span.Slice(rec + 8, 4));
            uint tLength = BinaryPrimitives.ReadUInt32BigEndian(fontBytes.Span.Slice(rec + 12, 4));

            if (tOffset + tLength > (uint)fontBytes.Length)
                throw new PdfFormatException("FONT-FORMAT", $"Table '{tag}' extends beyond font bounds");

            tables[tag] = (tOffset, tLength);
        }

        // --- Step 3: cmap → GIDs ---
        if (!tables.TryGetValue("loca", out var locaTable) || !tables.TryGetValue("glyf", out _))
            return new FontSubsetResult(fontBytes, new Dictionary<ushort, ushort>(), Array.Empty<ushort>(), new Dictionary<int, ushort>()); // malformed; pass through

        // Resolve codepoints through the parsed face so format 12 (astral planes, and BMP
        // codepoints only mapped there) is honored, not just format 4.
        TrueTypeFontFace face = TrueTypeFontFace.TryParse(fontBytes)
            ?? throw new PdfFormatException("FONT-FORMAT", "Font is missing required head/hhea tables");
        Dictionary<int, ushort> cpToOldGid = BuildCpToOldGid(face, usedCodepoints);
        var usedGids = new HashSet<ushort>(cpToOldGid.Values) { 0 }; // always include .notdef
        // Shaped glyphs (ligatures, contextual forms, mark variants) have no
        // codepoint of their own; retain them explicitly.
        if (extraGlyphIds is not null)
            usedGids.UnionWith(extraGlyphIds);

        // --- Step 4: composite glyph closure ---
        int indexToLocFormat = ReadIndexToLocFormat(fontBytes.Span, tables);
        ExpandCompositeGlyphs(fontBytes.Span, tables, usedGids, indexToLocFormat);

        // --- Step 5: Build subset font ---
        return BuildSubsetFont(fontBytes.Span, tables, usedGids, cpToOldGid, indexToLocFormat, stripHintingAndName);
    }

    // ── cmap parsing ─────────────────────────────────────────────────────────

    /// <summary>
    /// Codepoint → original GID for every used codepoint the font actually maps
    /// (format 4 with format 12 fall-through, plus astral codepoints via format 12).
    /// Unmapped codepoints get no entry: they render as .notdef and are reported by
    /// missing-glyph diagnostics diffing against the resulting CpToNewGid map.
    /// </summary>
    private static Dictionary<int, ushort> BuildCpToOldGid(
        TrueTypeFontFace face,
        IReadOnlySet<int> usedCodepoints)
    {
        var map = new Dictionary<int, ushort>(usedCodepoints.Count);
        foreach (int cp in usedCodepoints)
        {
            if (face.TryMapCodepointToGid(cp, out ushort gid))
                map[cp] = gid;
        }
        return map;
    }

    // ── composite glyph closure ───────────────────────────────────────────────

    private static void ExpandCompositeGlyphs(
        ReadOnlySpan<byte> font,
        Dictionary<string, (uint offset, uint length)> tables,
        HashSet<ushort> usedGids,
        int indexToLocFormat)
    {
        var pending = new Queue<ushort>(usedGids);
        while (pending.Count > 0)
        {
            ushort gid = pending.Dequeue();
            foreach (ushort comp in GetComponentGids(font, tables, gid, indexToLocFormat))
            {
                if (usedGids.Add(comp))
                    pending.Enqueue(comp);
            }
        }
    }

    private static bool IsComposite(ReadOnlySpan<byte> font, (uint offset, uint length) glyf,
        (uint offset, uint length) loca, ushort gid, int indexToLocFormat)
    {
        int glyfStart = GetGlyfOffset(font, loca, gid, indexToLocFormat);
        if (glyfStart < 0) return false;
        if ((int)glyf.offset + glyfStart + 2 > font.Length) return false;
        short numContours = (short)BinaryPrimitives.ReadUInt16BigEndian(
            font.Slice((int)glyf.offset + glyfStart, 2));
        return numContours < 0;
    }

    private static List<ushort> GetComponentGids(
        ReadOnlySpan<byte> font,
        Dictionary<string, (uint offset, uint length)> tables,
        ushort gid,
        int indexToLocFormat)
    {
        var result = new List<ushort>();
        if (!tables.TryGetValue("glyf", out var glyf) || !tables.TryGetValue("loca", out var loca))
            return result;

        if (!IsComposite(font, glyf, loca, gid, indexToLocFormat))
            return result;

        int glyfStart = GetGlyfOffset(font, loca, gid, indexToLocFormat);
        if (glyfStart < 0) return result;

        int pos = (int)glyf.offset + glyfStart + 10; // skip numberOfContours(2)+bbox(8)
        const ushort MORE_COMPONENTS = 0x0020;
        const ushort ARG_1_AND_2_ARE_WORDS = 0x0001;
        const ushort WE_HAVE_A_SCALE = 0x0008;
        const ushort WE_HAVE_AN_X_AND_Y_SCALE = 0x0040;
        const ushort WE_HAVE_A_TWO_BY_TWO = 0x0080;

        while (pos + 4 <= font.Length)
        {
            ushort flags = BinaryPrimitives.ReadUInt16BigEndian(font.Slice(pos, 2));
            ushort compGid = BinaryPrimitives.ReadUInt16BigEndian(font.Slice(pos + 2, 2));
            result.Add(compGid);

            pos += 4;
            pos += (flags & ARG_1_AND_2_ARE_WORDS) != 0 ? 4 : 2;
            if ((flags & WE_HAVE_A_TWO_BY_TWO) != 0) pos += 8;
            else if ((flags & WE_HAVE_AN_X_AND_Y_SCALE) != 0) pos += 4;
            else if ((flags & WE_HAVE_A_SCALE) != 0) pos += 2;

            if ((flags & MORE_COMPONENTS) == 0) break;
        }

        return result;
    }

    private static int GetGlyfOffset(ReadOnlySpan<byte> font, (uint offset, uint length) loca,
        ushort gid, int indexToLocFormat)
    {
        if (indexToLocFormat == 1)
        {
            int idx = (int)loca.offset + gid * 4;
            if (idx + 8 > font.Length) return -1;
            uint o0 = BinaryPrimitives.ReadUInt32BigEndian(font.Slice(idx, 4));
            uint o1 = BinaryPrimitives.ReadUInt32BigEndian(font.Slice(idx + 4, 4));
            return o0 == o1 ? -1 : (int)o0; // empty glyph if equal
        }
        else
        {
            int idx = (int)loca.offset + gid * 2;
            if (idx + 4 > font.Length) return -1;
            uint o0 = (uint)BinaryPrimitives.ReadUInt16BigEndian(font.Slice(idx, 2)) * 2;
            uint o1 = (uint)BinaryPrimitives.ReadUInt16BigEndian(font.Slice(idx + 2, 2)) * 2;
            return o0 == o1 ? -1 : (int)o0;
        }
    }

    private static int ReadIndexToLocFormat(ReadOnlySpan<byte> font,
        Dictionary<string, (uint offset, uint length)> tables)
    {
        if (!tables.TryGetValue("head", out var head)) return 0;
        int off = (int)head.offset + 50;
        if (off + 2 > font.Length) return 0;
        return BinaryPrimitives.ReadInt16BigEndian(font.Slice(off, 2));
    }

    // ── subset font builder ───────────────────────────────────────────────────

    private static FontSubsetResult BuildSubsetFont(
        ReadOnlySpan<byte> src,
        Dictionary<string, (uint offset, uint length)> srcTables,
        HashSet<ushort> usedGids,
        Dictionary<int, ushort> cpToOldGid,
        int srcLocFormat,
        bool stripHintingAndName = false)
    {
        ushort[] sortedGids = [.. usedGids.OrderBy(g => g)];
        int newGlyphCount = sortedGids.Length;
        var oldToNew = new Dictionary<ushort, ushort>(newGlyphCount);
        for (ushort ni = 0; ni < sortedGids.Length; ni++)
            oldToNew[sortedGids[ni]] = ni;

        // Build rebuilt table data
        (byte[] glyfData, int[] glyphPaddedLengths) = BuildGlyfTable(
            src, srcTables, sortedGids, oldToNew, srcLocFormat, stripHintingAndName);
        byte[] locaData = BuildLocaTable(glyphPaddedLengths); // long format
        byte[] hheaData = CopyTable(src, srcTables, "hhea");
        if (hheaData.Length < 36)
            throw new PdfFormatException("FONT-FORMAT", "Missing or truncated hhea table");
        int metricCount = BinaryPrimitives.ReadUInt16BigEndian(hheaData.AsSpan(34));
        byte[] hmtxData = BuildHmtxTable(src, srcTables, sortedGids, metricCount);
        // The subset writes a full advance/bearing pair for every retained glyph.
        BinaryPrimitives.WriteUInt16BigEndian(hheaData.AsSpan(34), (ushort)newGlyphCount);
        (byte[] cmapData, IReadOnlyDictionary<int, ushort> cpToNewGid) = BuildCmapTable(cpToOldGid, oldToNew);
        byte[] maxpData = PatchMaxp(src, srcTables, (ushort)newGlyphCount, stripHintingAndName);
        byte[] headData = PatchHead(src, srcTables); // checksumAdjustment set at end

        // Decide which tables to include
        var outTables = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["cmap"] = cmapData,
            ["glyf"] = glyfData,
            ["head"] = headData,
            ["hhea"] = hheaData,
            ["hmtx"] = hmtxData,
            ["loca"] = locaData,
            ["maxp"] = maxpData,
        };

        if (srcTables.ContainsKey("OS/2")) outTables["OS/2"] = CopyTable(src, srcTables, "OS/2");
        if (!stripHintingAndName && srcTables.ContainsKey("name"))
            outTables["name"] = CopyTable(src, srcTables, "name");
        // Glyph IDs have changed. PDF uses explicit positions and ToUnicode, so
        // copying the source kern pairs or glyph-name indices would be incorrect.
        if (srcTables.TryGetValue("post", out var post) && post.length >= 32)
        {
            byte[] header = src.Slice((int)post.offset, 32).ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(header, 0x00030000u); // post 3.0 has no glyph names.
            outTables["post"] = header;
        }
        if (!stripHintingAndName)
        {
            if (srcTables.ContainsKey("cvt ")) outTables["cvt "] = CopyTable(src, srcTables, "cvt ");
            if (srcTables.ContainsKey("fpgm")) outTables["fpgm"] = CopyTable(src, srcTables, "fpgm");
            if (srcTables.ContainsKey("prep")) outTables["prep"] = CopyTable(src, srcTables, "prep");
        }

        string[] sortedTags = [.. outTables.Keys.OrderBy(t => t, StringComparer.Ordinal)];
        int numOut = sortedTags.Length;

        // Calculate layout
        int headerSize = 12 + numOut * 16;
        // Pad each table to 4-byte boundary
        int[] tableAlignedSizes = new int[numOut];
        int[] tableOffsets = new int[numOut];
        int dataPos = headerSize;
        for (int i = 0; i < numOut; i++)
        {
            tableOffsets[i] = dataPos;
            int len = outTables[sortedTags[i]].Length;
            tableAlignedSizes[i] = (len + 3) & ~3;
            dataPos += tableAlignedSizes[i];
        }

        byte[] output = new byte[dataPos];

        // Write sfnt header
        BinaryPrimitives.WriteUInt32BigEndian(output, SfntVersionTTF);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(4), (ushort)numOut);
        int sr = MaxPow2Le(numOut) * 16;
        int es = Log2(MaxPow2Le(numOut));
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(6), (ushort)sr);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(8), (ushort)es);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(10), (ushort)(numOut * 16 - sr));

        // Write table records and data
        int headTableIdx = -1;
        for (int i = 0; i < numOut; i++)
        {
            string tag = sortedTags[i];
            byte[] data = outTables[tag];
            int recOff = 12 + i * 16;

            // Tag
            byte[] tagBytes = Encoding.ASCII.GetBytes(tag.PadRight(4)[..4]);
            tagBytes.CopyTo(output, recOff);

            // Checksum
            uint ck = CalcChecksum(data);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(recOff + 4), ck);

            // Offset and length
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(recOff + 8), (uint)tableOffsets[i]);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(recOff + 12), (uint)data.Length);

            // Copy data
            data.CopyTo(output, tableOffsets[i]);

            if (tag == "head") headTableIdx = i;
        }

        // Whole-file checksum and write checksumAdjustment
        uint fileChecksum = CalcChecksum(output);
        uint adjustment = 0xB1B0AFBAu - fileChecksum;
        if (headTableIdx >= 0)
        {
            int headDataOff = tableOffsets[headTableIdx] + 8; // checksumAdjustment at offset 8 in head
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(headDataOff), adjustment);
        }

        return new FontSubsetResult(
            new ReadOnlyMemory<byte>(output),
            oldToNew,
            sortedGids,
            cpToNewGid);
    }

    // ── table builders ────────────────────────────────────────────────────────

    private static (byte[] Glyf, int[] PaddedLengths) BuildGlyfTable(ReadOnlySpan<byte> src,
        Dictionary<string, (uint offset, uint length)> tables,
        ushort[] sortedGids,
        Dictionary<ushort, ushort> oldToNew,
        int srcLocFormat,
        bool stripInstructions)
    {
        var paddedLengths = new int[sortedGids.Length];
        if (!tables.TryGetValue("glyf", out var glyf) || !tables.TryGetValue("loca", out var loca))
            return ([], paddedLengths);

        var ms = new MemoryStream();
        for (int gi = 0; gi < sortedGids.Length; gi++)
        {
            ushort gid = sortedGids[gi];
            int glyfOff = GetGlyfOffset(src, loca, gid, srcLocFormat);
            if (glyfOff < 0)
            {
                // empty glyph — write nothing (loca consecutive entries will be equal)
                continue;
            }

            int absOff = (int)glyf.offset + glyfOff;
            if (absOff + 2 > src.Length) continue;

            short numContours = (short)BinaryPrimitives.ReadUInt16BigEndian(src.Slice(absOff, 2));

            int glyfLen;
            // Determine glyph length from next loca entry
            if (srcLocFormat == 1)
            {
                int locIdx = (int)loca.offset + gid * 4;
                if (locIdx + 8 > src.Length) continue;
                uint o0 = BinaryPrimitives.ReadUInt32BigEndian(src.Slice(locIdx, 4));
                uint o1 = BinaryPrimitives.ReadUInt32BigEndian(src.Slice(locIdx + 4, 4));
                glyfLen = (int)(o1 - o0);
            }
            else
            {
                int locIdx = (int)loca.offset + gid * 2;
                if (locIdx + 4 > src.Length) continue;
                uint o0 = (uint)BinaryPrimitives.ReadUInt16BigEndian(src.Slice(locIdx, 2)) * 2;
                uint o1 = (uint)BinaryPrimitives.ReadUInt16BigEndian(src.Slice(locIdx + 2, 2)) * 2;
                glyfLen = (int)(o1 - o0);
            }

            if (glyfLen <= 0 || absOff + glyfLen > src.Length) continue;

            byte[] glyphBytes = src.Slice(absOff, glyfLen).ToArray();

            if (numContours < 0) // composite — remap component GIDs
                PatchCompositeGlyph(glyphBytes, oldToNew);
            if (stripInstructions)
                glyphBytes = StripGlyphInstructions(glyphBytes, numContours);

            // Pad to 4-byte boundary
            ms.Write(glyphBytes);
            int pad = (4 - (glyphBytes.Length & 3)) & 3;
            for (int p = 0; p < pad; p++) ms.WriteByte(0);
            paddedLengths[gi] = glyphBytes.Length + pad;
        }

        return (ms.ToArray(), paddedLengths);
    }

    /// <summary>
    /// Removes TrueType instructions from one glyph: simple glyphs carry
    /// instructionLength+instructions after the contour end-points; composite
    /// glyphs flag WE_HAVE_INSTRUCTIONS (0x0100) on the last component and
    /// append instructionLength+instructions after the components. Malformed
    /// glyphs are returned unchanged rather than corrupted.
    /// </summary>
    private static byte[] StripGlyphInstructions(byte[] glyph, short numContours)
    {
        if (numContours >= 0)
        {
            int instrLenPos = 10 + numContours * 2;
            if (instrLenPos + 2 > glyph.Length) return glyph;
            int instrLen = BinaryPrimitives.ReadUInt16BigEndian(glyph.AsSpan(instrLenPos, 2));
            if (instrLen == 0) return glyph;
            int restPos = instrLenPos + 2 + instrLen;
            if (restPos > glyph.Length) return glyph;
            var result = new byte[glyph.Length - instrLen];
            glyph.AsSpan(0, instrLenPos).CopyTo(result);
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(instrLenPos, 2), 0);
            glyph.AsSpan(restPos).CopyTo(result.AsSpan(instrLenPos + 2));
            return result;
        }

        const ushort MORE_COMPONENTS = 0x0020;
        const ushort ARG_1_AND_2_ARE_WORDS = 0x0001;
        const ushort WE_HAVE_A_SCALE = 0x0008;
        const ushort WE_HAVE_AN_X_AND_Y_SCALE = 0x0040;
        const ushort WE_HAVE_A_TWO_BY_TWO = 0x0080;
        const ushort WE_HAVE_INSTRUCTIONS = 0x0100;
        int pos = 10;
        int lastFlagsPos = -1;
        ushort lastFlags = 0;
        while (pos + 4 <= glyph.Length)
        {
            ushort flags = BinaryPrimitives.ReadUInt16BigEndian(glyph.AsSpan(pos, 2));
            lastFlagsPos = pos;
            lastFlags = flags;
            pos += 4;
            pos += (flags & ARG_1_AND_2_ARE_WORDS) != 0 ? 4 : 2;
            if ((flags & WE_HAVE_A_TWO_BY_TWO) != 0) pos += 8;
            else if ((flags & WE_HAVE_AN_X_AND_Y_SCALE) != 0) pos += 4;
            else if ((flags & WE_HAVE_A_SCALE) != 0) pos += 2;
            if ((flags & MORE_COMPONENTS) == 0) break;
        }
        if (lastFlagsPos < 0 || (lastFlags & WE_HAVE_INSTRUCTIONS) == 0 || pos > glyph.Length)
            return glyph;
        byte[] trimmed = glyph.AsSpan(0, pos).ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(
            trimmed.AsSpan(lastFlagsPos, 2), (ushort)(lastFlags & ~WE_HAVE_INSTRUCTIONS));
        return trimmed;
    }

    private static void PatchCompositeGlyph(byte[] data, Dictionary<ushort, ushort> oldToNew)
    {
        const ushort MORE_COMPONENTS = 0x0020;
        const ushort ARG_1_AND_2_ARE_WORDS = 0x0001;
        const ushort WE_HAVE_A_SCALE = 0x0008;
        const ushort WE_HAVE_AN_X_AND_Y_SCALE = 0x0040;
        const ushort WE_HAVE_A_TWO_BY_TWO = 0x0080;

        int pos = 10; // skip numberOfContours(2) + bbox(8)
        while (pos + 4 <= data.Length)
        {
            ushort flags = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
            ushort oldGid = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 2, 2));
            if (oldToNew.TryGetValue(oldGid, out ushort newGid))
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(pos + 2, 2), newGid);

            pos += 4;
            pos += (flags & ARG_1_AND_2_ARE_WORDS) != 0 ? 4 : 2;
            if ((flags & WE_HAVE_A_TWO_BY_TWO) != 0) pos += 8;
            else if ((flags & WE_HAVE_AN_X_AND_Y_SCALE) != 0) pos += 4;
            else if ((flags & WE_HAVE_A_SCALE) != 0) pos += 2;

            if ((flags & MORE_COMPONENTS) == 0) break;
        }
    }

    private static byte[] BuildLocaTable(int[] glyphPaddedLengths)
    {
        // Long-format loca (indexToLocFormat = 1) over the rebuilt glyphs.
        byte[] result = new byte[(glyphPaddedLengths.Length + 1) * 4];
        uint curOff = 0;
        for (int ni = 0; ni < glyphPaddedLengths.Length; ni++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(ni * 4), curOff);
            curOff += (uint)glyphPaddedLengths[ni];
        }
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(glyphPaddedLengths.Length * 4), curOff);
        return result;
    }

    private static byte[] BuildHmtxTable(ReadOnlySpan<byte> src,
        Dictionary<string, (uint offset, uint length)> tables,
        ushort[] sortedGids, int metricCount)
    {
        if (!tables.TryGetValue("hmtx", out var hmtx) || metricCount == 0 || hmtx.length < metricCount * 4)
            throw new PdfFormatException("FONT-FORMAT", "Missing or invalid horizontal metrics");

        var metrics = src.Slice((int)hmtx.offset, (int)hmtx.length);
        byte[] result = new byte[sortedGids.Length * 4];
        for (int ni = 0; ni < sortedGids.Length; ni++)
        {
            int gid = sortedGids[ni];
            int advance = Math.Min(gid, metricCount - 1) * 4;
            // After the last complete metric only the advance is shared.
            int bearing = gid < metricCount ? advance + 2 : metricCount * 4 + (gid - metricCount) * 2;
            if (bearing + 2 > metrics.Length)
                throw new PdfFormatException("FONT-FORMAT", $"Missing horizontal bearing for glyph {gid}");
            metrics.Slice(advance, 2).CopyTo(result.AsSpan(ni * 4));
            metrics.Slice(bearing, 2).CopyTo(result.AsSpan(ni * 4 + 2));
        }

        return result;
    }

    private static (byte[] CmapBytes, IReadOnlyDictionary<int, ushort> CpToNewGid) BuildCmapTable(
        Dictionary<int, ushort> cpToOldGid,
        Dictionary<ushort, ushort> oldToNew)
    {
        // Remapped (codepoint, newGid) pairs, sorted by codepoint for deterministic output.
        var pairs = new List<(int Cp, ushort Gid)>(cpToOldGid.Count);
        foreach ((int cp, ushort oldGid) in cpToOldGid)
        {
            if (oldToNew.TryGetValue(oldGid, out ushort newGid))
                pairs.Add((cp, newGid));
        }
        pairs.Sort((a, b) => a.Cp.CompareTo(b.Cp));

        var cpToNewGid = new Dictionary<int, ushort>(pairs.Count);
        foreach ((int cp, ushort gid) in pairs)
            cpToNewGid[cp] = gid;

        var bmpPairs = pairs.Where(p => p.Cp <= 0xFFFF).ToList();
        bool hasAstral = pairs.Count > bmpPairs.Count;

        var ms = new MemoryStream();
        void WriteU16(ushort v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)(v & 0xFF)); }
        void WriteU32(uint v) { ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)(v >> 16)); ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)(v & 0xFF)); }

        // cmap header. BMP-only subsets keep the single (3,1) format 4 subtable byte-for-byte;
        // when astral codepoints are present a (3,10) format 12 subtable covering every pair
        // is added alongside it.
        int numSubtables = hasAstral ? 2 : 1;
        int fmt4Offset = 4 + numSubtables * 8;
        byte[] fmt4 = BuildCmapFormat4(bmpPairs);
        int fmt12Offset = fmt4Offset + ((fmt4.Length + 3) & ~3);

        WriteU16(0); WriteU16((ushort)numSubtables);
        WriteU16(3); WriteU16(1); WriteU32((uint)fmt4Offset); // Windows BMP
        if (hasAstral)
        {
            WriteU16(3); WriteU16(10); WriteU32((uint)fmt12Offset); // Windows full repertoire
        }

        ms.Write(fmt4);
        if (hasAstral)
        {
            while (ms.Length < fmt12Offset)
                ms.WriteByte(0);
            ms.Write(BuildCmapFormat12(pairs));
        }

        return (ms.ToArray(), cpToNewGid);
    }

    private static byte[] BuildCmapFormat4(List<(int Cp, ushort Gid)> bmpPairs)
    {
        // Each codepoint gets its own 1-cp segment for simplicity, plus the 0xFFFF terminator.
        var segments = bmpPairs
            .Select(p => (start: (ushort)p.Cp, end: (ushort)p.Cp, delta: (short)(p.Gid - p.Cp)))
            .ToList();
        segments.Add((0xFFFF, 0xFFFF, 1)); // terminator

        int segCount = segments.Count;
        int fmt4Len = 14 + segCount * 8 + 2; // header + 4 arrays + reservedPad

        var ms = new MemoryStream(fmt4Len);
        void WriteU16(ushort v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)(v & 0xFF)); }

        WriteU16(4); // format
        WriteU16((ushort)fmt4Len); // length
        WriteU16(0); // language
        WriteU16((ushort)(segCount * 2)); // segCountX2
        int sp2 = MaxPow2Le(segCount) * 2;
        WriteU16((ushort)sp2); // searchRange
        WriteU16((ushort)Log2(MaxPow2Le(segCount))); // entrySelector
        WriteU16((ushort)(segCount * 2 - sp2)); // rangeShift

        foreach (var seg in segments) WriteU16(seg.end);
        WriteU16(0); // reservedPad
        foreach (var seg in segments) WriteU16(seg.start);
        foreach (var seg in segments) WriteU16((ushort)seg.delta);
        foreach (var _ in segments) WriteU16(0); // idRangeOffsets: delta-only mapping

        return ms.ToArray();
    }

    private static byte[] BuildCmapFormat12(List<(int Cp, ushort Gid)> pairs)
    {
        // Merge runs of consecutive codepoints with consecutive GIDs into groups.
        var groups = new List<(uint Start, uint End, uint StartGlyph)>();
        foreach ((int cp, ushort gid) in pairs)
        {
            if (groups.Count > 0)
            {
                var last = groups[^1];
                if ((uint)cp == last.End + 1 && gid == last.StartGlyph + (last.End - last.Start) + 1)
                {
                    groups[^1] = (last.Start, (uint)cp, last.StartGlyph);
                    continue;
                }
            }
            groups.Add(((uint)cp, (uint)cp, gid));
        }

        var ms = new MemoryStream(16 + groups.Count * 12);
        void WriteU16(ushort v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)(v & 0xFF)); }
        void WriteU32(uint v) { ms.WriteByte((byte)(v >> 24)); ms.WriteByte((byte)(v >> 16)); ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)(v & 0xFF)); }

        WriteU16(12); // format
        WriteU16(0); // reserved
        WriteU32((uint)(16 + groups.Count * 12)); // length
        WriteU32(0); // language
        WriteU32((uint)groups.Count);
        foreach ((uint start, uint end, uint startGlyph) in groups)
        {
            WriteU32(start);
            WriteU32(end);
            WriteU32(startGlyph);
        }

        return ms.ToArray();
    }

    private static byte[] PatchMaxp(ReadOnlySpan<byte> src,
        Dictionary<string, (uint offset, uint length)> tables,
        ushort newGlyphCount,
        bool stripHinting = false)
    {
        if (!tables.TryGetValue("maxp", out var maxp)) return [];
        byte[] data = src.Slice((int)maxp.offset, (int)maxp.length).ToArray();
        if (data.Length >= 6)
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(4, 2), newGlyphCount);
        if (stripHinting && data.Length >= 32)
        {
            // maxZones=1; no twilight points/storage/function or instruction
            // definitions, stack, or instruction bytes remain in the subset.
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(14, 2), 1);
            for (int off = 16; off <= 26; off += 2)
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(off, 2), 0);
        }
        return data;
    }

    private static byte[] PatchHead(ReadOnlySpan<byte> src,
        Dictionary<string, (uint offset, uint length)> tables)
    {
        if (!tables.TryGetValue("head", out var head)) return [];
        byte[] data = src.Slice((int)head.offset, (int)head.length).ToArray();
        // indexToLocFormat = 1 (long format), at offset 50
        if (data.Length >= 52)
            BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(50, 2), 1);
        // checksumAdjustment = 0 initially (offset 8)
        if (data.Length >= 12)
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), 0);
        return data;
    }

    private static byte[] CopyTable(ReadOnlySpan<byte> src,
        Dictionary<string, (uint offset, uint length)> tables, string tag)
    {
        if (!tables.TryGetValue(tag, out var t)) return [];
        return src.Slice((int)t.offset, (int)t.length).ToArray();
    }

    // ── checksum utilities ────────────────────────────────────────────────────

    private static uint CalcChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int words = data.Length / 4;
        for (int i = 0; i < words; i++)
            sum += BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i * 4, 4));
        int rem = data.Length & 3;
        if (rem > 0)
        {
            uint last = 0;
            for (int b = 0; b < rem; b++)
                last |= (uint)data[words * 4 + b] << (24 - b * 8);
            sum += last;
        }
        return sum;
    }

    private static uint CalcChecksum(byte[] data) => CalcChecksum(data.AsSpan());

    // ── math helpers ─────────────────────────────────────────────────────────

    private static int MaxPow2Le(int n)
    {
        int p = 1;
        while (p * 2 <= n) p *= 2;
        return p;
    }

    private static int Log2(int n)
    {
        int r = 0;
        while (n > 1) { n >>= 1; r++; }
        return r;
    }
}
