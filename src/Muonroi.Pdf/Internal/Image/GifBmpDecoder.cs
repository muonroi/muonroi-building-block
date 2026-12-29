using System.Buffers.Binary;
using System.IO.Compression;

namespace Muonroi.Pdf.Internal.Image;

/// <summary>
/// Pure-managed GIF (first frame) and BMP decoders producing 8-bit RGB PNG bytes
/// for the writer pipeline. Market parity: browsers/Chromium accept GIF/BMP in
/// templates; rejecting them forced users to pre-convert assets.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal static class GifBmpDecoder
{
    private const int MaxPixels = 64 * 1024 * 1024;

    internal static bool IsGif(ReadOnlySpan<byte> d)
        => d.Length >= 6 && d[..3].SequenceEqual("GIF"u8);

    internal static bool IsBmp(ReadOnlySpan<byte> d)
        => d.Length >= 2 && d[0] == (byte)'B' && d[1] == (byte)'M';

    internal static DecodedImage DecodeGif(ReadOnlySpan<byte> data)
    {
        if (data.Length < 13)
            throw new PdfFormatException("IMG-FORMAT", "GIF data too short");
        int width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..10]);
        ValidateSize(width, height);
        byte packed = data[10];
        int pos = 13;
        byte[]? globalPalette = null;
        if ((packed & 0x80) != 0)
        {
            int paletteBytes = 3 * (1 << ((packed & 0x07) + 1));
            if (pos + paletteBytes > data.Length)
                throw new PdfFormatException("IMG-FORMAT", "GIF global color table truncated");
            globalPalette = data.Slice(pos, paletteBytes).ToArray();
            pos += paletteBytes;
        }

        int transparentIndex = -1;
        while (pos < data.Length)
        {
            byte marker = data[pos++];
            if (marker == 0x21) // extension
            {
                if (pos >= data.Length) break;
                byte label = data[pos++];
                if (label == 0xF9 && pos < data.Length) // graphic control
                {
                    int blockSize = data[pos];
                    if (pos + 1 + blockSize <= data.Length && blockSize >= 4
                        && (data[pos + 1] & 0x01) != 0)
                        transparentIndex = data[pos + 4];
                }
                pos = SkipSubBlocks(data, pos);
            }
            else if (marker == 0x2C) // image descriptor
            {
                if (pos + 9 > data.Length)
                    throw new PdfFormatException("IMG-FORMAT", "GIF image descriptor truncated");
                int imgW = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 4, 2));
                int imgH = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 6, 2));
                byte imgPacked = data[pos + 8];
                pos += 9;
                byte[]? palette = globalPalette;
                if ((imgPacked & 0x80) != 0)
                {
                    int paletteBytes = 3 * (1 << ((imgPacked & 0x07) + 1));
                    if (pos + paletteBytes > data.Length)
                        throw new PdfFormatException("IMG-FORMAT", "GIF local color table truncated");
                    palette = data.Slice(pos, paletteBytes).ToArray();
                    pos += paletteBytes;
                }
                if (palette is null)
                    throw new PdfFormatException("IMG-FORMAT", "GIF has no color table");
                if (pos >= data.Length)
                    throw new PdfFormatException("IMG-FORMAT", "GIF image data truncated");
                int minCodeSize = data[pos++];
                var compressed = new List<byte>();
                while (pos < data.Length)
                {
                    int blockLen = data[pos++];
                    if (blockLen == 0) break;
                    if (pos + blockLen > data.Length)
                        throw new PdfFormatException("IMG-FORMAT", "GIF data sub-block truncated");
                    compressed.AddRange(data.Slice(pos, blockLen));
                    pos += blockLen;
                }
                byte[] indices = LzwDecode(compressed.ToArray(), minCodeSize, imgW * imgH);
                bool interlaced = (imgPacked & 0x40) != 0;
                byte[] rgb = new byte[checked(width * height * 3)];
                Array.Fill(rgb, (byte)255);
                for (int y = 0; y < imgH && y < height; y++)
                {
                    int srcY = interlaced ? DeinterlaceRow(y, imgH) : y;
                    for (int x = 0; x < imgW && x < width; x++)
                    {
                        int idx = indices[srcY * imgW + x];
                        if (idx == transparentIndex) continue;
                        int p = idx * 3;
                        if (p + 2 >= palette.Length) continue;
                        int dst = (y * width + x) * 3;
                        rgb[dst] = palette[p];
                        rgb[dst + 1] = palette[p + 1];
                        rgb[dst + 2] = palette[p + 2];
                    }
                }
                return new DecodedImage(width, height, EncodePngRgb(rgb, width, height), "image/png");
            }
            else if (marker == 0x3B)
            {
                break;
            }
            else
            {
                throw new PdfFormatException("IMG-FORMAT", $"GIF unknown block marker 0x{marker:X2}");
            }
        }
        throw new PdfFormatException("IMG-FORMAT", "GIF contains no image frame");
    }

    internal static DecodedImage DecodeBmp(ReadOnlySpan<byte> data)
    {
        if (data.Length < 54)
            throw new PdfFormatException("IMG-FORMAT", "BMP data too short");
        int dataOffset = BinaryPrimitives.ReadInt32LittleEndian(data[10..14]);
        int headerSize = BinaryPrimitives.ReadInt32LittleEndian(data[14..18]);
        if (headerSize < 40)
            throw new PdfFormatException("IMG-FORMAT", "BMP BITMAPCOREHEADER is not supported");
        int width = BinaryPrimitives.ReadInt32LittleEndian(data[18..22]);
        int rawHeight = BinaryPrimitives.ReadInt32LittleEndian(data[22..26]);
        int planes = BinaryPrimitives.ReadUInt16LittleEndian(data[26..28]);
        int bpp = BinaryPrimitives.ReadUInt16LittleEndian(data[28..30]);
        int compression = BinaryPrimitives.ReadInt32LittleEndian(data[30..34]);
        if (planes != 1 || compression != 0 || bpp is not (24 or 32 or 8))
            throw new PdfFormatException("IMG-FORMAT",
                $"Unsupported BMP: bpp={bpp} compression={compression}. Supported: uncompressed 8/24/32-bit.");
        bool topDown = rawHeight < 0;
        int height = Math.Abs(rawHeight);
        ValidateSize(width, height);

        byte[]? palette = null;
        if (bpp == 8)
        {
            int colors = BinaryPrimitives.ReadInt32LittleEndian(data[46..50]);
            if (colors <= 0) colors = 256;
            int paletteStart = 14 + headerSize;
            if (paletteStart + colors * 4 > data.Length)
                throw new PdfFormatException("IMG-FORMAT", "BMP palette truncated");
            palette = data.Slice(paletteStart, colors * 4).ToArray();
        }

        int rowStride = ((width * bpp + 31) / 32) * 4;
        byte[] rgb = new byte[checked(width * height * 3)];
        for (int y = 0; y < height; y++)
        {
            int srcRow = topDown ? y : height - 1 - y;
            int rowStart = dataOffset + srcRow * rowStride;
            if (rowStart < 0 || rowStart >= data.Length)
                throw new PdfFormatException("IMG-FORMAT", "BMP pixel data truncated");
            for (int x = 0; x < width; x++)
            {
                int dst = (y * width + x) * 3;
                if (bpp == 8)
                {
                    int idx = data[rowStart + x];
                    int p = idx * 4;
                    if (palette is null || p + 2 >= palette.Length) continue;
                    rgb[dst] = palette[p + 2];
                    rgb[dst + 1] = palette[p + 1];
                    rgb[dst + 2] = palette[p];
                }
                else
                {
                    int src = rowStart + x * (bpp / 8);
                    if (src + 2 >= data.Length) break;
                    rgb[dst] = data[src + 2];
                    rgb[dst + 1] = data[src + 1];
                    rgb[dst + 2] = data[src];
                }
            }
        }
        return new DecodedImage(width, height, EncodePngRgb(rgb, width, height), "image/png");
    }

    private static void ValidateSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels)
            throw new PdfFormatException("IMG-FORMAT",
                $"Image dimensions {width}x{height} are outside the supported range.");
    }

    private static int SkipSubBlocks(ReadOnlySpan<byte> data, int pos)
    {
        while (pos < data.Length)
        {
            int blockLen = data[pos++];
            if (blockLen == 0) break;
            pos += blockLen;
        }
        return pos;
    }

    private static int DeinterlaceRow(int y, int height)
    {
        // GIF interlace pass order: rows 0,8,16.. / 4,12.. / 2,6,10.. / 1,3,5..
        int[] starts = [0, 4, 2, 1];
        int[] steps = [8, 8, 4, 2];
        int remaining = y;
        for (int pass = 0; pass < 4; pass++)
        {
            int count = (height - starts[pass] + steps[pass] - 1) / steps[pass];
            if (remaining < count)
                return starts[pass] + remaining * steps[pass];
            remaining -= count;
        }
        return y;
    }

    private static byte[] LzwDecode(byte[] compressed, int minCodeSize, int expectedPixels)
    {
        if (minCodeSize < 2 || minCodeSize > 8)
            throw new PdfFormatException("IMG-FORMAT", $"GIF LZW minimum code size {minCodeSize} is invalid");
        int clearCode = 1 << minCodeSize;
        int eoiCode = clearCode + 1;
        var output = new List<byte>(expectedPixels);
        var table = new List<byte[]>();
        void ResetTable()
        {
            table.Clear();
            for (int i = 0; i < clearCode; i++) table.Add([(byte)i]);
            table.Add([]); // clear
            table.Add([]); // eoi
        }
        ResetTable();
        int codeSize = minCodeSize + 1;
        byte[]? prev = null;
        int bitPos = 0;
        int totalBits = compressed.Length * 8;
        while (bitPos + codeSize <= totalBits && output.Count < expectedPixels)
        {
            int code = 0;
            for (int i = 0; i < codeSize; i++)
            {
                int bit = (compressed[(bitPos + i) / 8] >> ((bitPos + i) % 8)) & 1;
                code |= bit << i;
            }
            bitPos += codeSize;
            if (code == clearCode)
            {
                ResetTable();
                codeSize = minCodeSize + 1;
                prev = null;
                continue;
            }
            if (code == eoiCode) break;
            byte[] entry;
            if (code < table.Count && table[code].Length > 0)
                entry = table[code];
            else if (code == table.Count && prev is not null)
                entry = [.. prev, prev[0]];
            else
                throw new PdfFormatException("IMG-FORMAT", "GIF LZW stream is corrupt");
            output.AddRange(entry);
            if (prev is not null && table.Count < 4096)
            {
                table.Add([.. prev, entry[0]]);
                if (table.Count == (1 << codeSize) && codeSize < 12)
                    codeSize++;
            }
            prev = entry;
        }
        if (output.Count < expectedPixels)
            throw new PdfFormatException("IMG-FORMAT",
                $"GIF decoded {output.Count} pixels, expected {expectedPixels}");
        return output.ToArray();
    }

    internal static byte[] EncodePngRgb(byte[] rgb, int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8; ihdr[9] = 2;
        WriteChunk(ms, "IHDR", ihdr);
        using var raw = new MemoryStream();
        int rowBytes = width * 3;
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            raw.Write(rgb, y * rowBytes, rowBytes);
        }
        using var idat = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw.ToArray());
        WriteChunk(ms, "IDAT", idat.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        stream.Write(len);
        byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        uint crc = Crc32(typeBytes, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint Crc32(byte[] type, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in type) crc = Update(crc, b);
        foreach (byte b in data) crc = Update(crc, b);
        return crc ^ 0xFFFFFFFF;
        static uint Update(uint crc, byte b)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            return crc;
        }
    }
}
