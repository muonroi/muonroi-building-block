namespace Muonroi.Pdf.Internal.Image;

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]

internal static class DataUriDecoder
{
    /// <summary>
    /// Extracts the base64 <c>data:</c> URI from a CSS <c>background-image</c> value such as
    /// <c>url(data:...)</c> or <c>url('data:...')</c>. Shared by the image pipeline (which
    /// decodes it) and the box builder (which references it) so both agree on the key.
    /// </summary>
    internal static bool TryExtractCssDataUri(string? cssValue, out string dataUri)
    {
        dataUri = string.Empty;
        if (string.IsNullOrEmpty(cssValue)) return false;
        int open = cssValue.IndexOf("url(", StringComparison.OrdinalIgnoreCase);
        if (open < 0) return false;
        int start = open + "url(".Length;
        int end = cssValue.LastIndexOf(')');
        if (end <= start) return false;
        string uri = cssValue[start..end].Trim().Trim('\'', '"');
        if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || !uri.Contains("base64", StringComparison.OrdinalIgnoreCase))
            return false;
        dataUri = uri;
        return true;
    }

    internal static (ReadOnlyMemory<byte> Bytes, string ContentType) Decode(string dataUri)
    {
        if (!dataUri.StartsWith("data:", StringComparison.Ordinal))
            throw new PdfFormatException("IMG-FORMAT", "Not a data: URI");

        string rest = dataUri.Substring(5);

        int commaIdx = rest.IndexOf(',');
        if (commaIdx < 0)
            throw new PdfFormatException("IMG-FORMAT", "data: URI missing comma separator");

        string header = rest[..commaIdx];
        string dataStr = rest[(commaIdx + 1)..];

        bool isBase64 = header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
        string mediaType = isBase64 ? header[..^";base64".Length] : header;

        if (string.IsNullOrEmpty(mediaType))
            mediaType = "text/plain;charset=US-ASCII";

        string contentType = mediaType.Split(';')[0].Trim();
        if (string.IsNullOrEmpty(contentType))
            contentType = "text/plain";

        if (contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && !isBase64)
            throw new PdfFormatException("IMG-FORMAT", "data: URI image payload must be base64-encoded");

        dataStr = dataStr.Replace("\r", "").Replace("\n", "").Replace(" ", "");

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(dataStr);
        }
        catch (FormatException ex)
        {
            throw new PdfFormatException("IMG-FORMAT", "Invalid base64 in data: URI", ex);
        }

        return (new ReadOnlyMemory<byte>(bytes), contentType);
    }
}
