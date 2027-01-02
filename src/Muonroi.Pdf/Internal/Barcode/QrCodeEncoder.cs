namespace Muonroi.Pdf.Internal.Barcode;

/// <summary>
/// Pure-managed QR Code encoder (ISO/IEC 18004): byte mode over UTF-8, error-correction
/// levels M and Q, automatic version selection (1-40), Reed-Solomon over GF(256) with
/// primitive polynomial x^8+x^4+x^3+x^2+1 (0x11D), and mask selection by the standard
/// penalty rules. No ECI segment is emitted; decoders commonly assume UTF-8 for byte mode.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
internal static class QrCodeEncoder
{
    private const int QuietZone = 4;

    // Indexed [ecc][version]; ecc 0 = M, 1 = Q. Index 0 unused.
    private static readonly int[][] EccCodewordsPerBlock =
    [
        [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26, 26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28],
        [-1, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24, 28, 26, 24, 20, 30, 24, 28, 28, 26, 30, 28, 30, 30, 30, 30, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
    ];

    private static readonly int[][] NumEccBlocks =
    [
        [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16, 17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49],
        [-1, 1, 1, 2, 2, 4, 4, 6, 6, 8, 8, 8, 10, 12, 16, 12, 17, 16, 18, 21, 20, 23, 23, 25, 27, 29, 34, 34, 35, 38, 40, 43, 45, 48, 51, 53, 56, 59, 62, 65, 68],
    ];

    private static int EccIndex(PdfBarcodeEcc ecc) => ecc == PdfBarcodeEcc.Q ? 1 : 0;

    // Format-information ECC indicator bits: M = 00, Q = 11.
    private static int EccFormatBits(PdfBarcodeEcc ecc) => ecc == PdfBarcodeEcc.Q ? 0b11 : 0b00;

    public static BarcodeModules Encode(string value, PdfBarcodeEcc ecc)
    {
        byte[] data = Encoding.UTF8.GetBytes(value);
        int version = ChooseVersion(data.Length, ecc);
        return Encode(data, value, ecc, version, mask: -1);
    }

    /// <summary>Encodes at a fixed version/mask (mask -1 = penalty-based selection). Test seam.</summary>
    internal static BarcodeModules Encode(string value, PdfBarcodeEcc ecc, int version, int mask)
        => Encode(Encoding.UTF8.GetBytes(value), value, ecc, version, mask);

    private static BarcodeModules Encode(byte[] data, string display, PdfBarcodeEcc ecc, int version, int mask)
    {
        byte[] dataCodewords = BuildDataCodewords(data, ecc, version);
        byte[] allCodewords = AddEccAndInterleave(dataCodewords, ecc, version);

        int size = version * 4 + 17;
        var modules = new bool[size * size];
        var isFunction = new bool[size * size];
        DrawFunctionPatterns(modules, isFunction, version);
        DrawCodewords(modules, isFunction, allCodewords);

        int chosenMask = mask;
        if (chosenMask < 0)
        {
            int bestPenalty = int.MaxValue;
            for (int m = 0; m < 8; m++)
            {
                ApplyMask(modules, isFunction, m);
                DrawFormatBits(modules, isFunction, ecc, m);
                int penalty = PenaltyScore(modules, size);
                if (penalty < bestPenalty)
                {
                    bestPenalty = penalty;
                    chosenMask = m;
                }
                ApplyMask(modules, isFunction, m); // XOR again to undo
            }
        }
        ApplyMask(modules, isFunction, chosenMask);
        DrawFormatBits(modules, isFunction, ecc, chosenMask);

        // Frame with the 4-module quiet zone.
        int framed = size + QuietZone * 2;
        var dark = new bool[framed * framed];
        for (int y = 0; y < size; y++)
            Array.Copy(modules, y * size, dark, (y + QuietZone) * framed + QuietZone, size);

        return new BarcodeModules
        {
            Type = PdfBarcodeType.QrCode,
            DisplayText = display,
            Width = framed,
            Height = framed,
            Dark = dark,
            QrVersion = version,
            QrMask = chosenMask,
        };
    }

    private static int ChooseVersion(int dataLength, PdfBarcodeEcc ecc)
    {
        for (int version = 1; version <= 40; version++)
        {
            int countBits = version <= 9 ? 8 : 16;
            int neededBits = 4 + countBits + dataLength * 8;
            if (neededBits <= DataCapacityCodewords(version, ecc) * 8)
                return version;
        }
        throw new PdfFormatException("BARCODE-VALUE",
            $"QR value of {dataLength} UTF-8 bytes exceeds the capacity of version 40 at ECC level {ecc} " +
            $"({DataCapacityCodewords(40, ecc) - 2} bytes). Shorten the value or use ECC M.");
    }

    internal static int DataCapacityCodewords(int version, PdfBarcodeEcc ecc)
    {
        int e = EccIndex(ecc);
        return RawDataModules(version) / 8 - EccCodewordsPerBlock[e][version] * NumEccBlocks[e][version];
    }

    private static int RawDataModules(int version)
    {
        int result = (16 * version + 128) * version + 64;
        if (version >= 2)
        {
            int numAlign = version / 7 + 2;
            result -= (25 * numAlign - 10) * numAlign - 55;
            if (version >= 7)
                result -= 36;
        }
        return result;
    }

    private static byte[] BuildDataCodewords(byte[] data, PdfBarcodeEcc ecc, int version)
    {
        int capacityBits = DataCapacityCodewords(version, ecc) * 8;
        int countBits = version <= 9 ? 8 : 16;
        if (4 + countBits + data.Length * 8 > capacityBits)
            throw new PdfFormatException("BARCODE-VALUE",
                $"QR value of {data.Length} UTF-8 bytes does not fit version {version} at ECC level {ecc}.");

        var bits = new BitBuffer(capacityBits);
        bits.Append(0b0100, 4); // byte mode
        bits.Append(data.Length, countBits);
        foreach (byte b in data)
            bits.Append(b, 8);

        // Terminator, pad to byte boundary, then alternating pad bytes 0xEC/0x11.
        bits.Append(0, Math.Min(4, capacityBits - bits.Length));
        bits.Append(0, (8 - bits.Length % 8) % 8);
        for (int pad = 0xEC; bits.Length < capacityBits; pad ^= 0xEC ^ 0x11)
            bits.Append(pad, 8);
        return bits.ToBytes();
    }

    private static byte[] AddEccAndInterleave(byte[] data, PdfBarcodeEcc ecc, int version)
    {
        int e = EccIndex(ecc);
        int numBlocks = NumEccBlocks[e][version];
        int eccPerBlock = EccCodewordsPerBlock[e][version];
        int totalCodewords = RawDataModules(version) / 8;
        int shortBlockLength = totalCodewords / numBlocks;
        int longBlockCount = totalCodewords % numBlocks;

        var blocks = new byte[numBlocks][];
        int offset = 0;
        byte[] divisor = ReedSolomonDivisor(eccPerBlock);
        for (int i = 0; i < numBlocks; i++)
        {
            int dataLength = shortBlockLength - eccPerBlock + (i >= numBlocks - longBlockCount ? 1 : 0);
            var block = new byte[shortBlockLength + 1]; // last byte unused for short blocks
            Array.Copy(data, offset, block, 0, dataLength);
            offset += dataLength;
            byte[] remainder = ReedSolomonRemainder(block.AsSpan(0, dataLength), divisor);
            Array.Copy(remainder, 0, block, block.Length - eccPerBlock, eccPerBlock);
            blocks[i] = block;
        }

        var result = new byte[totalCodewords];
        int index = 0;
        for (int i = 0; i < blocks[0].Length; i++)
        {
            for (int j = 0; j < blocks.Length; j++)
            {
                // Skip the padding slot of short blocks (the data/ECC boundary column).
                if (i != shortBlockLength - eccPerBlock || j >= numBlocks - longBlockCount)
                    result[index++] = blocks[j][i];
            }
        }
        return result;
    }

    // GF(256) with primitive element 2: multiply via Russian peasant with reduction 0x11D.
    private static byte GfMultiply(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            if (((y >> i) & 1) != 0)
                z ^= x;
        }
        return (byte)z;
    }

    /// <summary>Generator polynomial coefficients (highest degree first, leading 1 omitted).</summary>
    private static byte[] ReedSolomonDivisor(int degree)
    {
        var result = new byte[degree];
        result[^1] = 1;
        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < result.Length; j++)
            {
                result[j] = GfMultiply(result[j], (byte)root);
                if (j + 1 < result.Length)
                    result[j] ^= result[j + 1];
            }
            root = GfMultiply((byte)root, 0x02);
        }
        return result;
    }

    private static byte[] ReedSolomonRemainder(ReadOnlySpan<byte> data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (byte b in data)
        {
            int factor = b ^ result[0];
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < result.Length; i++)
                result[i] ^= GfMultiply(divisor[i], (byte)factor);
        }
        return result;
    }

    private static void DrawFunctionPatterns(bool[] modules, bool[] isFunction, int version)
    {
        int size = version * 4 + 17;

        // Timing patterns.
        for (int i = 0; i < size; i++)
        {
            SetFunction(modules, isFunction, size, 6, i, i % 2 == 0);
            SetFunction(modules, isFunction, size, i, 6, i % 2 == 0);
        }

        // Finder patterns with separators.
        DrawFinder(modules, isFunction, size, 3, 3);
        DrawFinder(modules, isFunction, size, size - 4, 3);
        DrawFinder(modules, isFunction, size, 3, size - 4);

        // Alignment patterns (skip the three corners overlapping finders).
        int[] align = AlignmentPatternPositions(version, size);
        for (int i = 0; i < align.Length; i++)
        {
            for (int j = 0; j < align.Length; j++)
            {
                bool corner = (i == 0 && j == 0) || (i == 0 && j == align.Length - 1) || (i == align.Length - 1 && j == 0);
                if (!corner)
                    DrawAlignment(modules, isFunction, size, align[j], align[i]);
            }
        }

        // Reserve format information (drawn after masking) and draw version information.
        DrawFormatBits(modules, isFunction, PdfBarcodeEcc.M, 0);
        if (version >= 7)
            DrawVersionBits(modules, isFunction, version);
    }

    private static void DrawFinder(bool[] modules, bool[] isFunction, int size, int cx, int cy)
    {
        for (int dy = -4; dy <= 4; dy++)
        {
            for (int dx = -4; dx <= 4; dx++)
            {
                int x = cx + dx, y = cy + dy;
                if (x < 0 || x >= size || y < 0 || y >= size)
                    continue;
                int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                SetFunction(modules, isFunction, size, x, y, dist != 2 && dist != 4);
            }
        }
    }

    private static void DrawAlignment(bool[] modules, bool[] isFunction, int size, int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
                SetFunction(modules, isFunction, size, cx + dx, cy + dy,
                    Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    internal static int[] AlignmentPatternPositions(int version, int size)
    {
        if (version == 1)
            return [];
        int num = version / 7 + 2;
        int step = version == 32 ? 26 : (version * 4 + num * 2 + 1) / (num * 2 - 2) * 2;
        var result = new int[num];
        result[0] = 6;
        int pos = size - 7;
        for (int i = num - 1; i >= 1; i--)
        {
            result[i] = pos;
            pos -= step;
        }
        return result;
    }

    internal static int FormatBits(PdfBarcodeEcc ecc, int mask)
    {
        int data = EccFormatBits(ecc) << 3 | mask;
        int rem = data;
        for (int i = 0; i < 10; i++)
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        return ((data << 10) | rem) ^ 0x5412;
    }

    internal static int VersionBits(int version)
    {
        int rem = version;
        for (int i = 0; i < 12; i++)
            rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        return version << 12 | rem;
    }

    private static void DrawFormatBits(bool[] modules, bool[] isFunction, PdfBarcodeEcc ecc, int mask)
    {
        int size = (int)Math.Sqrt(modules.Length);
        int bits = FormatBits(ecc, mask);
        for (int i = 0; i <= 5; i++)
            SetFunction(modules, isFunction, size, 8, i, GetBit(bits, i));
        SetFunction(modules, isFunction, size, 8, 7, GetBit(bits, 6));
        SetFunction(modules, isFunction, size, 8, 8, GetBit(bits, 7));
        SetFunction(modules, isFunction, size, 7, 8, GetBit(bits, 8));
        for (int i = 9; i < 15; i++)
            SetFunction(modules, isFunction, size, 14 - i, 8, GetBit(bits, i));
        for (int i = 0; i < 8; i++)
            SetFunction(modules, isFunction, size, size - 1 - i, 8, GetBit(bits, i));
        for (int i = 8; i < 15; i++)
            SetFunction(modules, isFunction, size, 8, size - 15 + i, GetBit(bits, i));
        SetFunction(modules, isFunction, size, 8, size - 8, true); // dark module
    }

    private static void DrawVersionBits(bool[] modules, bool[] isFunction, int version)
    {
        int size = version * 4 + 17;
        int bits = VersionBits(version);
        for (int i = 0; i < 18; i++)
        {
            bool bit = GetBit(bits, i);
            SetFunction(modules, isFunction, size, size - 11 + i % 3, i / 3, bit);
            SetFunction(modules, isFunction, size, i / 3, size - 11 + i % 3, bit);
        }
    }

    private static bool GetBit(int value, int index) => ((value >>> index) & 1) != 0;

    private static void SetFunction(bool[] modules, bool[] isFunction, int size, int x, int y, bool dark)
    {
        modules[y * size + x] = dark;
        isFunction[y * size + x] = true;
    }

    private static void DrawCodewords(bool[] modules, bool[] isFunction, byte[] data)
    {
        int size = (int)Math.Sqrt(modules.Length);
        int i = 0; // bit index
        // Zigzag in 2-column bands from bottom-right, skipping column 6.
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;
            for (int vert = 0; vert < size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? size - 1 - vert : vert;
                    if (!isFunction[y * size + x] && i < data.Length * 8)
                    {
                        modules[y * size + x] = GetBit(data[i >>> 3], 7 - (i & 7));
                        i++;
                    }
                }
            }
        }
        // Remaining modules are remainder bits (0); masking applies to them as data modules.
    }

    private static void ApplyMask(bool[] modules, bool[] isFunction, int mask)
    {
        int size = (int)Math.Sqrt(modules.Length);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                bool invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (y / 2 + x / 3) % 2 == 0,
                    5 => (x * y) % 2 + (x * y) % 3 == 0,
                    6 => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
                    _ => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
                };
                if (invert && !isFunction[y * size + x])
                    modules[y * size + x] = !modules[y * size + x];
            }
        }
    }

    /// <summary>ISO penalty score (lower is better): runs, 2x2 blocks, finder-like patterns, dark ratio.</summary>
    private static int PenaltyScore(bool[] modules, int size)
    {
        int score = 0;

        // Rule 1: runs of >= 5 same-color modules in rows and columns.
        for (int y = 0; y < size; y++)
            score += RunPenalty(modules, size, y, horizontal: true);
        for (int x = 0; x < size; x++)
            score += RunPenalty(modules, size, x, horizontal: false);

        // Rule 2: 2x2 blocks of the same color.
        for (int y = 0; y < size - 1; y++)
        {
            for (int x = 0; x < size - 1; x++)
            {
                bool c = modules[y * size + x];
                if (c == modules[y * size + x + 1] && c == modules[(y + 1) * size + x] && c == modules[(y + 1) * size + x + 1])
                    score += 3;
            }
        }

        // Rule 3: finder-like 1011101 pattern with a 4-module light area on either side.
        // Out-of-symbol modules count as light (the quiet zone).
        for (int y = 0; y < size; y++)
            score += FinderLikePenalty(modules, size, y, horizontal: true);
        for (int x = 0; x < size; x++)
            score += FinderLikePenalty(modules, size, x, horizontal: false);

        // Rule 4: deviation of the dark-module proportion from 50%.
        int dark = 0;
        foreach (bool m in modules)
            if (m) dark++;
        int total = size * size;
        int k = (int)Math.Ceiling(Math.Abs(dark * 20L - total * 10L) / (double)total) - 1;
        score += k * 10;
        return score;
    }

    private static int RunPenalty(bool[] modules, int size, int line, bool horizontal)
    {
        int score = 0;
        bool runColor = horizontal ? modules[line * size] : modules[line];
        int runLength = 1;
        for (int i = 1; i < size; i++)
        {
            bool c = horizontal ? modules[line * size + i] : modules[i * size + line];
            if (c == runColor)
            {
                runLength++;
            }
            else
            {
                if (runLength >= 5)
                    score += 3 + (runLength - 5);
                runColor = c;
                runLength = 1;
            }
        }
        if (runLength >= 5)
            score += 3 + (runLength - 5);
        return score;
    }

    private static int FinderLikePenalty(bool[] modules, int size, int line, bool horizontal)
    {
        int score = 0;
        // Slide an 11-module window; positions outside the symbol are light.
        for (int start = -4; start < size; start++)
        {
            bool matchA = true, matchB = true; // 00001011101 / 10111010000
            for (int i = 0; i < 11; i++)
            {
                int pos = start + i;
                bool dark = pos >= 0 && pos < size &&
                            (horizontal ? modules[line * size + pos] : modules[pos * size + line]);
                bool a = i is 4 or 6 or 7 or 8 or 10;
                bool b = i is 0 or 2 or 3 or 4 or 6;
                if (dark != a) matchA = false;
                if (dark != b) matchB = false;
            }
            if (matchA || matchB)
                score += 40;
        }
        return score;
    }

    private sealed class BitBuffer(int capacityBits)
    {
        private readonly List<bool> _bits = new(capacityBits);
        public int Length => _bits.Count;

        public void Append(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
                _bits.Add(((value >>> i) & 1) != 0);
        }

        public byte[] ToBytes()
        {
            var result = new byte[_bits.Count / 8];
            for (int i = 0; i < _bits.Count; i++)
                if (_bits[i])
                    result[i >>> 3] |= (byte)(0x80 >>> (i & 7));
            return result;
        }
    }
}
