namespace Muonroi.Pdf.Internal.Barcode;

/// <summary>
/// Encoded barcode symbol as a module matrix. <see cref="Dark"/> is row-major
/// (<c>Dark[y * Width + x]</c>) and includes the quiet zone, so renderers can paint it
/// verbatim. One-dimensional symbologies have <see cref="Height"/> 1 (a single module row
/// that renderers stretch vertically); QR codes are square.
/// </summary>
internal sealed class BarcodeModules
{
    public required PdfBarcodeType Type { get; init; }

    /// <summary>Normalized human-readable value (check digit appended for EAN-13/UPC-A, upper-cased for Code 39).</summary>
    public required string DisplayText { get; init; }

    public required int Width { get; init; }
    public required int Height { get; init; }
    public required bool[] Dark { get; init; }

    /// <summary>QR version 1-40; 0 for one-dimensional symbologies.</summary>
    public int QrVersion { get; init; }

    /// <summary>QR mask pattern 0-7; -1 for one-dimensional symbologies.</summary>
    public int QrMask { get; init; } = -1;

    public bool IsDark(int x, int y) => Dark[y * Width + x];

    /// <summary>Horizontal runs of dark modules, as (x, y, length) in module coordinates.</summary>
    public IEnumerable<(int X, int Y, int Length)> Runs()
    {
        for (int y = 0; y < Height; y++)
        {
            int x = 0;
            while (x < Width)
            {
                if (!Dark[y * Width + x])
                {
                    x++;
                    continue;
                }
                int start = x;
                while (x < Width && Dark[y * Width + x])
                    x++;
                yield return (start, y, x - start);
            }
        }
    }
}

/// <summary>Dispatches to the pure-managed symbology encoders. All validation failures are
/// <see cref="PdfFormatException"/> with a <c>BARCODE-*</c> rule id; nothing renders blank silently.</summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
internal static class BarcodeEncoder
{
    /// <summary>Maximum accepted value length per symbology (characters, before encoding).</summary>
    public static int MaxValueLength(PdfBarcodeType type) => type switch
    {
        PdfBarcodeType.QrCode => 2331, // byte capacity of version 40, ECC M
        PdfBarcodeType.Code128 => 200,
        PdfBarcodeType.Code39 => 200,
        PdfBarcodeType.Ean13 => 13,
        PdfBarcodeType.UpcA => 12,
        _ => 0,
    };

    public static BarcodeModules Encode(PdfBarcodeType type, string? value, PdfBarcodeEcc ecc)
    {
        if (string.IsNullOrEmpty(value))
            throw new PdfFormatException("BARCODE-VALUE", $"Barcode value must not be empty (type '{type}').");
        if (value.Length > MaxValueLength(type))
            throw new PdfFormatException("BARCODE-VALUE",
                $"Barcode value length {value.Length} exceeds the {MaxValueLength(type)}-character limit for type '{type}'.");

        return type switch
        {
            PdfBarcodeType.QrCode => QrCodeEncoder.Encode(value, ecc),
            PdfBarcodeType.Code128 => Code128Encoder.Encode(value),
            PdfBarcodeType.Ean13 => Ean13Encoder.Encode(value, upcA: false),
            PdfBarcodeType.UpcA => Ean13Encoder.Encode(value, upcA: true),
            PdfBarcodeType.Code39 => Code39Encoder.Encode(value),
            _ => throw new PdfFormatException("BARCODE-TYPE", $"Unknown barcode type '{type}'."),
        };
    }
}
