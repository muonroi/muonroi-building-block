// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Rasterizer.Internal;

/// <summary>
/// Baseline DCT JPEG decoder (ITU T.81): Huffman entropy decoding, IDCT,
/// chroma upsampling (4:4:4/4:2:2/4:2:0/4:1:1), restart markers, grayscale,
/// YCbCr and Adobe APP14 CMYK/YCCK. Progressive JPEG is rejected with a typed
/// error (documented v1 limit).
/// </summary>
internal static class JpegDecoder
{
    private static readonly int[] Zigzag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    private sealed class Component
    {
        public int Id;
        public int H, V;
        public int QuantTable;
        public int DcTable, AcTable;
        public int Width, Height;
        public byte[] Plane = [];
        public int DcPrediction;
    }

    private sealed class HuffmanTable
    {
        public int[] Counts = new int[17];
        public byte[] Symbols = [];
        public int[] MinCode = new int[17];
        public int[] MaxCode = new int[17];
        public int[] ValPtr = new int[17];
    }

    /// <returns>RGBA pixels, width, height. Alpha is opaque.</returns>
    public static (byte[] Rgba, int Width, int Height) Decode(byte[] data)
    {
        if (data.Length < 2 || data[0] != 0xFF || data[1] != 0xD8)
            throw Error("not a JPEG stream (missing SOI)");
        var quantTables = new int[4][];
        var dcTables = new HuffmanTable?[4];
        var acTables = new HuffmanTable?[4];
        var components = new List<Component>();
        int width = 0, height = 0, restartInterval = 0, adobeTransform = -1;
        int pos = 2;
        while (pos + 1 < data.Length)
        {
            if (data[pos] != 0xFF) { pos++; continue; }
            byte marker = data[pos + 1];
            while (marker == 0xFF && pos + 2 < data.Length) { pos++; marker = data[pos + 1]; }
            pos += 2;
            if (marker == 0xD9) break; // EOI
            if (marker is >= 0xD0 and <= 0xD7 || marker == 0x01) continue;
            if (pos + 2 > data.Length) break;
            int length = (data[pos] << 8) | data[pos + 1];
            if (length < 2 || pos + length > data.Length + 2)
                throw Error("truncated segment");
            ReadOnlySpan<byte> segment = data.AsSpan(pos + 2, Math.Min(length - 2, data.Length - pos - 2));
            switch (marker)
            {
                case 0xDB: // DQT
                {
                    int p = 0;
                    while (p < segment.Length)
                    {
                        int precision = segment[p] >> 4;
                        int id = segment[p] & 0x0F;
                        p++;
                        var table = new int[64];
                        for (int i = 0; i < 64; i++)
                        {
                            table[Zigzag[i]] = precision == 0
                                ? segment[p + i]
                                : (segment[p + i * 2] << 8) | segment[p + i * 2 + 1];
                        }
                        p += precision == 0 ? 64 : 128;
                        if (id < 4) quantTables[id] = table;
                    }
                    break;
                }
                case 0xC4: // DHT
                {
                    int p = 0;
                    while (p < segment.Length)
                    {
                        int type = segment[p] >> 4;
                        int id = segment[p] & 0x0F;
                        p++;
                        var table = new HuffmanTable();
                        int total = 0;
                        for (int i = 1; i <= 16; i++) { table.Counts[i] = segment[p + i - 1]; total += table.Counts[i]; }
                        p += 16;
                        table.Symbols = segment.Slice(p, total).ToArray();
                        p += total;
                        BuildHuffman(table);
                        if (id < 4)
                        {
                            if (type == 0) dcTables[id] = table;
                            else acTables[id] = table;
                        }
                    }
                    break;
                }
                case 0xC0: case 0xC1: // SOF0/SOF1 baseline/extended sequential
                {
                    int precision = segment[0];
                    if (precision != 8) throw Error($"unsupported JPEG precision {precision}");
                    height = (segment[1] << 8) | segment[2];
                    width = (segment[3] << 8) | segment[4];
                    int count = segment[5];
                    components.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        components.Add(new Component
                        {
                            Id = segment[6 + i * 3],
                            H = segment[7 + i * 3] >> 4,
                            V = segment[7 + i * 3] & 0x0F,
                            QuantTable = segment[8 + i * 3],
                        });
                    }
                    break;
                }
                case 0xC2:
                    throw Error("progressive JPEG is not supported in v1; re-encode as baseline");
                case 0xDD: // DRI
                    restartInterval = (segment[0] << 8) | segment[1];
                    break;
                case 0xEE: // APP14 Adobe
                    if (segment.Length >= 12 && segment[..5].SequenceEqual("Adobe"u8))
                        adobeTransform = segment[11];
                    break;
                case 0xDA: // SOS
                {
                    int count = segment[0];
                    var scan = new List<Component>();
                    for (int i = 0; i < count; i++)
                    {
                        int id = segment[1 + i * 2];
                        Component? component = components.Find(c => c.Id == id);
                        if (component is null) throw Error("scan component not in frame");
                        component.DcTable = segment[2 + i * 2] >> 4;
                        component.AcTable = segment[2 + i * 2] & 0x0F;
                        scan.Add(component);
                    }
                    int scanStart = pos + length;
                    DecodeScan(data, scanStart, scan, components, width, height,
                        quantTables, dcTables, acTables, restartInterval);
                    return ToRgba(components, width, height, adobeTransform);
                }
            }
            pos += length;
        }
        throw Error("no JPEG scan data found");
    }

    private static void BuildHuffman(HuffmanTable table)
    {
        int code = 0, index = 0;
        for (int len = 1; len <= 16; len++)
        {
            if (table.Counts[len] > 0)
            {
                table.ValPtr[len] = index;
                table.MinCode[len] = code;
                index += table.Counts[len];
                code += table.Counts[len];
                table.MaxCode[len] = code - 1;
            }
            else
            {
                table.MaxCode[len] = -1;
            }
            code <<= 1;
        }
    }

    private sealed class BitReader(byte[] data, int pos)
    {
        public int Pos { get; private set; } = pos;
        private int _bitBuffer;
        private int _bitCount;

        public int ReadBit()
        {
            if (_bitCount == 0)
            {
                if (Pos >= data.Length) return 1;
                byte b = data[Pos++];
                if (b == 0xFF)
                {
                    if (Pos < data.Length && data[Pos] == 0x00) Pos++;
                    else if (Pos < data.Length && data[Pos] is >= 0xD0 and <= 0xD7)
                    {
                        Pos++; // restart marker inside stream (handled by caller counts)
                        return ReadBit();
                    }
                }
                _bitBuffer = b;
                _bitCount = 8;
            }
            int bit = (_bitBuffer >> 7) & 1;
            _bitBuffer <<= 1;
            _bitCount--;
            return bit;
        }

        public int ReadBits(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++) value = (value << 1) | ReadBit();
            return value;
        }

        public void AlignToRestart()
        {
            _bitCount = 0;
            // Skip to just past the next RSTn marker.
            while (Pos + 1 < data.Length)
            {
                if (data[Pos] == 0xFF && data[Pos + 1] is >= 0xD0 and <= 0xD7)
                {
                    Pos += 2;
                    return;
                }
                if (data[Pos] == 0xFF && data[Pos + 1] == 0x00) { Pos += 2; continue; }
                Pos++;
            }
        }
    }

    private static int DecodeHuffman(BitReader reader, HuffmanTable table)
    {
        int code = reader.ReadBit();
        for (int len = 1; len <= 16; len++)
        {
            if (table.MaxCode[len] >= 0 && code <= table.MaxCode[len])
                return table.Symbols[table.ValPtr[len] + (code - table.MinCode[len])];
            code = (code << 1) | reader.ReadBit();
        }
        throw Error("invalid Huffman code");
    }

    private static int ReceiveExtend(BitReader reader, int size)
    {
        if (size == 0) return 0;
        int value = reader.ReadBits(size);
        if (value < (1 << (size - 1))) value -= (1 << size) - 1;
        return value;
    }

    private static void DecodeScan(byte[] data, int scanStart, List<Component> scan,
        List<Component> all, int width, int height,
        int[][] quantTables, HuffmanTable?[] dcTables, HuffmanTable?[] acTables,
        int restartInterval)
    {
        int hMax = all.Max(c => c.H), vMax = all.Max(c => c.V);
        foreach (Component c in all)
        {
            c.Width = (int)Math.Ceiling(width * (double)c.H / hMax);
            c.Height = (int)Math.Ceiling(height * (double)c.V / vMax);
            c.Plane = new byte[((c.Width + 7) / 8 * 8) * ((c.Height + 7) / 8 * 8)];
            c.DcPrediction = 0;
        }
        var reader = new BitReader(data, scanStart);
        var block = new int[64];
        int mcusX = (int)Math.Ceiling(width / (8.0 * hMax));
        int mcusY = (int)Math.Ceiling(height / (8.0 * vMax));
        int mcuCount = 0;
        for (int my = 0; my < mcusY; my++)
        {
            for (int mx = 0; mx < mcusX; mx++)
            {
                if (restartInterval > 0 && mcuCount > 0 && mcuCount % restartInterval == 0)
                {
                    reader.AlignToRestart();
                    foreach (Component c in scan) c.DcPrediction = 0;
                }
                mcuCount++;
                foreach (Component c in scan)
                {
                    for (int by = 0; by < c.V; by++)
                    {
                        for (int bx = 0; bx < c.H; bx++)
                        {
                            DecodeBlock(reader, c, quantTables, dcTables, acTables, block);
                            int planeWidth = (c.Width + 7) / 8 * 8;
                            int destX = (mx * c.H + bx) * 8;
                            int destY = (my * c.V + by) * 8;
                            for (int y = 0; y < 8; y++)
                                for (int x = 0; x < 8; x++)
                                    c.Plane[(destY + y) * planeWidth + destX + x] =
                                        (byte)Math.Clamp(block[y * 8 + x] + 128, 0, 255);
                        }
                    }
                }
            }
        }
    }

    private static void DecodeBlock(BitReader reader, Component component,
        int[][] quantTables, HuffmanTable?[] dcTables, HuffmanTable?[] acTables, int[] block)
    {
        Array.Clear(block);
        HuffmanTable dc = dcTables[component.DcTable] ?? throw Error("missing DC table");
        HuffmanTable ac = acTables[component.AcTable] ?? throw Error("missing AC table");
        int[] quant = quantTables[component.QuantTable] ?? throw Error("missing quant table");
        int size = DecodeHuffman(reader, dc);
        component.DcPrediction += ReceiveExtend(reader, size);
        block[0] = component.DcPrediction * quant[0];
        int k = 1;
        while (k < 64)
        {
            int rs = DecodeHuffman(reader, ac);
            int run = rs >> 4, sz = rs & 0x0F;
            if (sz == 0)
            {
                if (run != 15) break;
                k += 16;
            }
            else
            {
                k += run;
                if (k >= 64) break;
                block[Zigzag[k]] = ReceiveExtend(reader, sz) * quant[Zigzag[k]];
                k++;
            }
        }
        Idct(block);
    }

    private static void Idct(int[] block)
    {
        // Float separable IDCT (AAN-style direct form; clarity over speed for v1).
        var temp = new double[64];
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                double sum = 0;
                for (int u = 0; u < 8; u++)
                {
                    double cu = u == 0 ? Math.Sqrt(0.5) : 1;
                    sum += cu * block[y * 8 + u]
                        * Math.Cos((2 * x + 1) * u * Math.PI / 16);
                }
                temp[y * 8 + x] = sum * 0.5;
            }
        }
        for (int x = 0; x < 8; x++)
        {
            for (int y = 0; y < 8; y++)
            {
                double sum = 0;
                for (int v = 0; v < 8; v++)
                {
                    double cv = v == 0 ? Math.Sqrt(0.5) : 1;
                    sum += cv * temp[v * 8 + x]
                        * Math.Cos((2 * y + 1) * v * Math.PI / 16);
                }
                block[y * 8 + x] = (int)Math.Round(sum * 0.5);
            }
        }
    }

    private static (byte[], int, int) ToRgba(List<Component> components,
        int width, int height, int adobeTransform)
    {
        var rgba = new byte[checked(width * height * 4)];
        int hMax = components.Max(c => c.H), vMax = components.Max(c => c.V);
        byte Sample(Component c, int x, int y)
        {
            int sx = Math.Min(c.Width - 1, x * c.H / hMax);
            int sy = Math.Min(c.Height - 1, y * c.V / vMax);
            int planeWidth = (c.Width + 7) / 8 * 8;
            return c.Plane[sy * planeWidth + sx];
        }
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                if (components.Count == 1)
                {
                    byte g = Sample(components[0], x, y);
                    rgba[i] = rgba[i + 1] = rgba[i + 2] = g;
                }
                else if (components.Count == 3)
                {
                    double yy = Sample(components[0], x, y);
                    double cb = Sample(components[1], x, y) - 128;
                    double cr = Sample(components[2], x, y) - 128;
                    if (adobeTransform == 0)
                    {
                        rgba[i] = (byte)yy;
                        rgba[i + 1] = (byte)(cb + 128);
                        rgba[i + 2] = (byte)(cr + 128);
                    }
                    else
                    {
                        rgba[i] = ClampByte(yy + 1.402 * cr);
                        rgba[i + 1] = ClampByte(yy - 0.34414 * cb - 0.71414 * cr);
                        rgba[i + 2] = ClampByte(yy + 1.772 * cb);
                    }
                }
                else if (components.Count == 4)
                {
                    double c1 = Sample(components[0], x, y);
                    double c2 = Sample(components[1], x, y);
                    double c3 = Sample(components[2], x, y);
                    double k = Sample(components[3], x, y);
                    if (adobeTransform == 2)
                    {
                        // YCCK -> CMYK -> RGB
                        double cb = c2 - 128, cr = c3 - 128;
                        double r = c1 + 1.402 * cr;
                        double g = c1 - 0.34414 * cb - 0.71414 * cr;
                        double b = c1 + 1.772 * cb;
                        rgba[i] = ClampByte(r * k / 255);
                        rgba[i + 1] = ClampByte(g * k / 255);
                        rgba[i + 2] = ClampByte(b * k / 255);
                    }
                    else
                    {
                        // Adobe CMYK is inverted.
                        rgba[i] = ClampByte(c1 * k / 255);
                        rgba[i + 1] = ClampByte(c2 * k / 255);
                        rgba[i + 2] = ClampByte(c3 * k / 255);
                    }
                }
                rgba[i + 3] = 255;
            }
        }
        return (rgba, width, height);
    }

    private static byte ClampByte(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);

    private static PdfFormatException Error(string message) =>
        new("rasterizer.jpeg", $"JPEG decode error: {message}.");
}
