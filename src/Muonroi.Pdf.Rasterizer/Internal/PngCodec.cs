// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Rasterizer.Internal;

/// <summary>
/// PNG encode (RGBA8) and decode (8/16-bit gray, RGB, palette, gray+alpha,
/// RGBA; non-interlaced). Adam7 interlaced input is rejected with a typed
/// error (documented v1 limit).
/// </summary>
internal static class PngCodec
{
    public static byte[] EncodeRgba(byte[] rgba, int width, int height)
    {
        // Stream rows straight into the compressor: previously the raw
        // filtered image was materialized (plus ToArray copies), allocating
        // several full-page buffers per encode on the OCR path.
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (int y = 0; y < height; y++)
            {
                zlib.WriteByte(0); // filter None
                zlib.Write(rgba.AsSpan(y * width * 4, width * 4));
            }
        }
        using var output = new MemoryStream((int)compressed.Length + 64);
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(output, "IHDR", w =>
        {
            WriteU32(w, (uint)width);
            WriteU32(w, (uint)height);
            w.WriteByte(8); // bit depth
            w.WriteByte(6); // RGBA
            w.WriteByte(0); w.WriteByte(0); w.WriteByte(0);
        });
        // pHYs is omitted; DPI is carried by callers out of band.
        if (compressed.TryGetBuffer(out ArraySegment<byte> segment))
            WriteChunk(output, "IDAT", segment.AsSpan());
        else
            WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", _ => { });
        return output.ToArray();
    }

    public static (byte[] Rgba, int Width, int Height) Decode(byte[] png)
    {
        if (png.Length < 8 || !png.AsSpan(0, 8).SequenceEqual(
                new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw Error("not a PNG stream");
        int width = 0, height = 0, bitDepth = 8, colorType = 6, interlace = 0;
        byte[]? palette = null, transparency = null;
        using var idat = new MemoryStream();
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            int length = (int)ReadU32(png, pos);
            string type = Encoding.Latin1.GetString(png, pos + 4, 4);
            ReadOnlySpan<byte> data = png.AsSpan(pos + 8, Math.Min(length, png.Length - pos - 8));
            switch (type)
            {
                case "IHDR":
                    width = (int)ReadU32(data, 0);
                    height = (int)ReadU32(data, 4);
                    bitDepth = data[8];
                    colorType = data[9];
                    interlace = data[12];
                    break;
                case "PLTE": palette = data.ToArray(); break;
                case "tRNS": transparency = data.ToArray(); break;
                case "IDAT": idat.Write(data); break;
                case "IEND": pos = png.Length; break;
            }
            pos += 12 + length;
        }
        if (width <= 0 || height <= 0) throw Error("missing IHDR");
        if (interlace != 0) throw Error("interlaced (Adam7) PNG is not supported in v1");
        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0) throw Error($"unsupported PNG color type {colorType}");
        if (bitDepth is not (1 or 2 or 4 or 8 or 16)) throw Error($"unsupported bit depth {bitDepth}");

        byte[] filtered;
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
        using (var raw = new MemoryStream())
        {
            zlib.CopyTo(raw);
            filtered = raw.ToArray();
        }
        int rowBytes = (width * channels * bitDepth + 7) / 8;
        int bpp = Math.Max(1, channels * bitDepth / 8);
        var unfiltered = new byte[height * rowBytes];
        for (int y = 0; y < height; y++)
        {
            int src = y * (rowBytes + 1);
            if (src + rowBytes >= filtered.Length && src >= filtered.Length) break;
            int filter = src < filtered.Length ? filtered[src] : 0;
            for (int i = 0; i < rowBytes && src + 1 + i < filtered.Length; i++)
            {
                int left = i >= bpp ? unfiltered[y * rowBytes + i - bpp] : 0;
                int up = y > 0 ? unfiltered[(y - 1) * rowBytes + i] : 0;
                int upLeft = y > 0 && i >= bpp ? unfiltered[(y - 1) * rowBytes + i - bpp] : 0;
                int value = filter switch
                {
                    0 => filtered[src + 1 + i],
                    1 => filtered[src + 1 + i] + left,
                    2 => filtered[src + 1 + i] + up,
                    3 => filtered[src + 1 + i] + (left + up) / 2,
                    4 => filtered[src + 1 + i] + PdfDoc.Paeth(left, up, upLeft),
                    _ => filtered[src + 1 + i],
                };
                unfiltered[y * rowBytes + i] = (byte)value;
            }
        }

        var rgba = new byte[checked(width * height * 4)];
        int Sample(int x, int y, int channel)
        {
            int bitIndex = (y * width + x) * channels * bitDepth + channel * bitDepth;
            int byteIndex = y * rowBytes + (x * channels * bitDepth + channel * bitDepth) / 8;
            _ = bitIndex;
            return bitDepth switch
            {
                8 => unfiltered[byteIndex],
                16 => unfiltered[byteIndex],
                _ => ExtractBits(unfiltered, y * rowBytes, x * channels + channel, bitDepth),
            };
        }
        int Scale(int sample) => bitDepth switch
        {
            1 => sample * 255,
            2 => sample * 85,
            4 => sample * 17,
            _ => sample,
        };
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                switch (colorType)
                {
                    case 0:
                    {
                        int g = Scale(Sample(x, y, 0));
                        rgba[i] = rgba[i + 1] = rgba[i + 2] = (byte)g;
                        rgba[i + 3] = 255;
                        if (transparency is { Length: >= 2 })
                        {
                            int transparentGray = (transparency[0] << 8) | transparency[1];
                            if (Sample(x, y, 0) == transparentGray) rgba[i + 3] = 0;
                        }
                        break;
                    }
                    case 2:
                        rgba[i] = (byte)Scale(Sample(x, y, 0));
                        rgba[i + 1] = (byte)Scale(Sample(x, y, 1));
                        rgba[i + 2] = (byte)Scale(Sample(x, y, 2));
                        rgba[i + 3] = 255;
                        break;
                    case 3:
                    {
                        int index = Sample(x, y, 0);
                        if (palette is not null && index * 3 + 2 < palette.Length)
                        {
                            rgba[i] = palette[index * 3];
                            rgba[i + 1] = palette[index * 3 + 1];
                            rgba[i + 2] = palette[index * 3 + 2];
                        }
                        rgba[i + 3] = transparency is not null && index < transparency.Length
                            ? transparency[index] : (byte)255;
                        break;
                    }
                    case 4:
                    {
                        int g = Scale(Sample(x, y, 0));
                        rgba[i] = rgba[i + 1] = rgba[i + 2] = (byte)g;
                        rgba[i + 3] = (byte)Scale(Sample(x, y, 1));
                        break;
                    }
                    case 6:
                        rgba[i] = (byte)Scale(Sample(x, y, 0));
                        rgba[i + 1] = (byte)Scale(Sample(x, y, 1));
                        rgba[i + 2] = (byte)Scale(Sample(x, y, 2));
                        rgba[i + 3] = (byte)Scale(Sample(x, y, 3));
                        break;
                }
            }
        }
        return (rgba, width, height);
    }

    private static int ExtractBits(byte[] data, int rowStart, int sampleIndex, int bitDepth)
    {
        int bitPos = sampleIndex * bitDepth;
        int byteIndex = rowStart + bitPos / 8;
        if (byteIndex >= data.Length) return 0;
        int shift = 8 - bitDepth - bitPos % 8;
        int mask = (1 << bitDepth) - 1;
        return (data[byteIndex] >> shift) & mask;
    }

    private static void WriteChunk(Stream output, string type, Action<Stream> writeData)
    {
        using var data = new MemoryStream();
        writeData(data);
        if (data.TryGetBuffer(out ArraySegment<byte> segment))
            WriteChunk(output, type, segment.AsSpan());
        else
            WriteChunk(output, type, data.ToArray());
    }

    private static void WriteChunk(Stream output, string type, ReadOnlySpan<byte> bytes)
    {
        WriteU32(output, (uint)bytes.Length);
        Span<byte> typeBytes = stackalloc byte[4];
        Encoding.Latin1.GetBytes(type, typeBytes);
        output.Write(typeBytes);
        output.Write(bytes);
        WriteU32(output, Crc32(typeBytes, bytes));
    }

    private static void WriteU32(Stream stream, uint value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static uint ReadU32(ReadOnlySpan<byte> data, int offset) =>
        (uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3]);

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in type) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFF;
    }

    private static PdfFormatException Error(string message) =>
        new("rasterizer.png", $"PNG decode error: {message}.");
}
