namespace Muonroi.Pdf.Rasterizer.Tests;

/// <summary>Minimal hand-built PDF for pixel-level rasterizer assertions.</summary>
internal static class SyntheticPdf
{
    public static byte[] Build(string content, string resources = "",
        double width = 200, double height = 200, string extraObjects = "",
        int rotate = 0)
    {
        var objects = new List<byte[]>();
        int Add(string body)
        {
            objects.Add(Encoding.ASCII.GetBytes(body));
            return objects.Count;
        }
        int AddStream(byte[] data, string dict)
        {
            using var memory = new MemoryStream();
            using (var zlib = new ZLibStream(memory, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(data);
            byte[] compressed = memory.ToArray();
            using var body = new MemoryStream();
            body.Write(Encoding.ASCII.GetBytes(
                $"<< /Length {compressed.Length} /Filter /FlateDecode {dict} >>\nstream\n"));
            body.Write(compressed);
            body.Write("\nendstream"u8);
            objects.Add(body.ToArray());
            return objects.Count;
        }
        // Extra objects are added first so content can reference them by
        // predictable numbers only via placeholders replaced by callers.
        int contentRef = AddStream(Encoding.ASCII.GetBytes(content), "");
        int pagesRef = objects.Count + 2;
        int pageRef = Add(
            $"<< /Type /Page /Parent {pagesRef} 0 R /MediaBox [0 0 {width} {height}] " +
            (rotate != 0 ? $"/Rotate {rotate} " : "") +
            $"/Resources << {resources} >> /Contents {contentRef} 0 R >>");
        Add($"<< /Type /Pages /Kids [{pageRef} 0 R] /Count 1 >>");
        int catalogRef = Add($"<< /Type /Catalog /Pages {pagesRef} 0 R >>");
        _ = extraObjects;
        using var output = new MemoryStream();
        output.Write("%PDF-1.7\n"u8);
        var offsets = new long[objects.Count + 1];
        for (int i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = output.Position;
            output.Write(Encoding.ASCII.GetBytes($"{i + 1} 0 obj\n"));
            output.Write(objects[i]);
            output.Write("\nendobj\n"u8);
        }
        long xref = output.Position;
        var sb = new StringBuilder();
        sb.Append("xref\n0 ").Append(objects.Count + 1).Append('\n');
        sb.Append("0000000000 65535 f \n");
        for (int i = 1; i <= objects.Count; i++)
            sb.Append(offsets[i].ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(objects.Count + 1)
          .Append(" /Root ").Append(catalogRef).Append(" 0 R >>\nstartxref\n")
          .Append(xref).Append("\n%%EOF\n");
        output.Write(Encoding.ASCII.GetBytes(sb.ToString()));
        return output.ToArray();
    }

    /// <summary>Pixel at PDF point coordinates (origin bottom-left) for a 72-DPI render.</summary>
    public static (byte R, byte G, byte B, byte A) PixelAt(RasterizedPage page, int x, int yFromBottom)
    {
        int y = page.Height - 1 - yFromBottom;
        int i = (y * page.Width + x) * 4;
        return (page.Rgba[i], page.Rgba[i + 1], page.Rgba[i + 2], page.Rgba[i + 3]);
    }
}
