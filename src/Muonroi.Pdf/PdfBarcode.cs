using Muonroi.Pdf.Internal.Barcode;

namespace Muonroi.Pdf;

/// <summary>Barcode symbologies supported by <see cref="PdfBarcode"/> and the <c>&lt;mr-barcode&gt;</c> element.</summary>
public enum PdfBarcodeType
{
    /// <summary>QR Code (ISO/IEC 18004), byte mode over UTF-8.</summary>
    QrCode,

    /// <summary>Code 128 (ISO/IEC 15417), automatic code-set B/C selection, printable ASCII.</summary>
    Code128,

    /// <summary>EAN-13 (GS1); 12 digits (check digit computed) or 13 (verified).</summary>
    Ean13,

    /// <summary>UPC-A (GS1); 11 digits (check digit computed) or 12 (verified).</summary>
    UpcA,

    /// <summary>Code 39 (ISO/IEC 16388); 0-9, A-Z and <c>- . $ / + %</c> and space.</summary>
    Code39,
}

/// <summary>QR Code error-correction level. Ignored by one-dimensional symbologies.</summary>
public enum PdfBarcodeEcc
{
    /// <summary>Medium: ~15% of codewords recoverable.</summary>
    M,

    /// <summary>Quartile: ~25% of codewords recoverable.</summary>
    Q,
}

/// <summary>
/// An encoded barcode symbol as a module matrix, including the quiet zone.
/// One-dimensional symbologies have <see cref="Height"/> 1; renderers stretch that row
/// vertically. QR codes are square.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
public sealed class PdfBarcodeSymbol
{
    private readonly BarcodeModules _modules;
    private string[]? _rows;

    internal PdfBarcodeSymbol(BarcodeModules modules) => _modules = modules;

    /// <summary>Symbology of this symbol.</summary>
    public PdfBarcodeType Type => _modules.Type;

    /// <summary>Normalized human-readable value (check digit appended for EAN-13/UPC-A, upper-cased for Code 39).</summary>
    public string Value => _modules.DisplayText;

    /// <summary>Symbol width in modules, including quiet zones.</summary>
    public int Width => _modules.Width;

    /// <summary>Symbol height in modules (1 for one-dimensional symbologies).</summary>
    public int Height => _modules.Height;

    /// <summary>QR version 1-40; 0 for one-dimensional symbologies.</summary>
    public int QrVersion => _modules.QrVersion;

    /// <summary>QR mask pattern 0-7; -1 for one-dimensional symbologies.</summary>
    public int QrMask => _modules.QrMask;

    /// <summary>True when the module at (<paramref name="x"/>, <paramref name="y"/>) is dark. Origin is top-left.</summary>
    public bool IsDark(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
            throw new PdfFormatException("BARCODE-RANGE",
                $"Module coordinate ({x}, {y}) is outside the {Width}x{Height} symbol.");
        return _modules.IsDark(x, y);
    }

    /// <summary>Module rows as strings of <c>#</c> (dark) and <c>.</c> (light), top row first.</summary>
    public IReadOnlyList<string> Rows => _rows ??= BuildRows();

    private string[] BuildRows()
    {
        var rows = new string[Height];
        var sb = new StringBuilder(Width);
        for (int y = 0; y < Height; y++)
        {
            sb.Clear();
            for (int x = 0; x < Width; x++)
                sb.Append(_modules.IsDark(x, y) ? '#' : '.');
            rows[y] = sb.ToString();
        }
        return rows;
    }
}

/// <summary>
/// Pure-managed barcode generation: QR Code, Code 128, EAN-13, UPC-A, and Code 39.
/// The same encoders back the <c>&lt;mr-barcode&gt;</c> HTML element, e.g.
/// <c>&lt;mr-barcode type="qr" value="https://example.com" size="120" ecc="m"&gt;&lt;/mr-barcode&gt;</c>
/// or <c>&lt;mr-barcode type="ean13" value="590123412345" size="200" text="true"&gt;&lt;/mr-barcode&gt;</c>
/// (<c>size</c> is the symbol width in CSS pixels; <c>text</c> toggles the human-readable
/// line under one-dimensional codes). Invalid values throw <see cref="PdfFormatException"/>
/// with a <c>BARCODE-*</c> rule id instead of rendering blank.
/// </summary>
public static class PdfBarcode
{
    /// <summary>Encodes <paramref name="value"/> into a module matrix (quiet zone included).</summary>
    /// <param name="type">Symbology to encode.</param>
    /// <param name="value">Value to encode. QR values are encoded as UTF-8 bytes.</param>
    /// <param name="ecc">QR error-correction level; ignored for one-dimensional symbologies.</param>
    public static PdfBarcodeSymbol Encode(PdfBarcodeType type, string value, PdfBarcodeEcc ecc = PdfBarcodeEcc.M)
        => new(BarcodeEncoder.Encode(type, value, ecc));

    /// <summary>
    /// Renders a standalone SVG document string (vector rects on a white background) that can
    /// be embedded in HTML for this or another renderer. One-dimensional codes include the
    /// human-readable value under the bars unless <paramref name="includeText"/> is false.
    /// </summary>
    /// <param name="type">Symbology to encode.</param>
    /// <param name="value">Value to encode.</param>
    /// <param name="sizePx">Symbol width in pixels; 0 selects the default (160 for QR, 240 for one-dimensional).</param>
    /// <param name="ecc">QR error-correction level.</param>
    /// <param name="includeText">Whether to draw the human-readable value under one-dimensional codes.</param>
    public static string ToSvgString(
        PdfBarcodeType type, string value, int sizePx = 0,
        PdfBarcodeEcc ecc = PdfBarcodeEcc.M, bool includeText = true)
    {
        BarcodeModules modules = BarcodeEncoder.Encode(type, value, ecc);
        bool isQr = type == PdfBarcodeType.QrCode;
        if (sizePx <= 0)
            sizePx = isQr ? 160 : 240;

        // One-dimensional bars get a nominal height of 1/3 the width, in module units.
        int barHeight = isQr ? modules.Height : Math.Max(24, modules.Width / 3);
        int textHeight = !isQr && includeText ? Math.Max(8, barHeight / 4) : 0;
        int viewHeight = barHeight + textHeight;
        int heightPx = (int)Math.Round(sizePx * (double)viewHeight / modules.Width);

        var sb = new StringBuilder();
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(sizePx)
          .Append("\" height=\"").Append(heightPx)
          .Append("\" viewBox=\"0 0 ").Append(modules.Width).Append(' ').Append(viewHeight)
          .Append("\" shape-rendering=\"crispEdges\">");
        sb.Append("<rect width=\"").Append(modules.Width).Append("\" height=\"").Append(viewHeight)
          .Append("\" fill=\"#ffffff\"/>");
        foreach ((int x, int y, int length) in modules.Runs())
        {
            int rectY = isQr ? y : 0;
            int rectHeight = isQr ? 1 : barHeight;
            sb.Append("<rect x=\"").Append(x).Append("\" y=\"").Append(rectY)
              .Append("\" width=\"").Append(length).Append("\" height=\"").Append(rectHeight)
              .Append("\" fill=\"#000000\"/>");
        }
        if (textHeight > 0)
        {
            sb.Append("<text x=\"").Append(modules.Width / 2).Append("\" y=\"").Append(viewHeight - 1)
              .Append("\" font-family=\"monospace\" font-size=\"").Append(textHeight)
              .Append("\" text-anchor=\"middle\" fill=\"#000000\">")
              .Append(EscapeXml(modules.DisplayText)).Append("</text>");
        }
        sb.Append("</svg>");
        return sb.ToString();
    }

    /// <summary>Parses an <c>&lt;mr-barcode type="..."&gt;</c> attribute value (case-insensitive).</summary>
    internal static bool TryParseType(string? raw, out PdfBarcodeType type)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "qr": type = PdfBarcodeType.QrCode; return true;
            case "code128": type = PdfBarcodeType.Code128; return true;
            case "ean13": type = PdfBarcodeType.Ean13; return true;
            case "upca": type = PdfBarcodeType.UpcA; return true;
            case "code39": type = PdfBarcodeType.Code39; return true;
            default: type = default; return false;
        }
    }

    private static string EscapeXml(string value) => value
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;")
        .Replace("\"", "&quot;");
}
