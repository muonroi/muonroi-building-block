namespace Muonroi.Pdf.Internal.Barcode;

/// <summary>
/// EAN-13 and UPC-A encoder (GS1). Accepts the body without check digit (12 digits for
/// EAN-13, 11 for UPC-A) and computes it, or the full code and verifies the check digit.
/// UPC-A is encoded as EAN-13 with a leading zero. Quiet zones: EAN-13 left 11 / right 7
/// modules, UPC-A 9 / 9.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
internal static class Ean13Encoder
{
    // Left-hand odd (L), left-hand even (G), right-hand (R) digit patterns.
    private static readonly string[] L =
        ["0001101", "0011001", "0010011", "0111101", "0100011", "0110001", "0101111", "0111011", "0110111", "0001011"];
    private static readonly string[] G =
        ["0100111", "0110011", "0011011", "0100001", "0011101", "0111001", "0000101", "0010001", "0001001", "0010111"];
    private static readonly string[] R =
        ["1110010", "1100110", "1101100", "1000010", "1011100", "1001110", "1010000", "1000100", "1001000", "1110100"];

    // L/G parity pattern of the six left digits, selected by the first digit.
    private static readonly string[] Parity =
        ["LLLLLL", "LLGLGG", "LLGGLG", "LLGGGL", "LGLLGG", "LGGLLG", "LGGGLL", "LGLGLG", "LGLGGL", "LGGLGL"];

    public static BarcodeModules Encode(string value, bool upcA)
    {
        string name = upcA ? "UPC-A" : "EAN-13";
        int bodyLength = upcA ? 11 : 12;
        if (value.Length != bodyLength && value.Length != bodyLength + 1)
            throw new PdfFormatException("BARCODE-VALUE",
                $"{name} value must be {bodyLength} digits (check digit computed) or {bodyLength + 1} digits (check digit verified); got {value.Length} characters.");
        for (int i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i]))
                throw new PdfFormatException("BARCODE-VALUE",
                    $"{name} value must contain digits only; found '{value[i]}' at index {i}.");
        }

        string body = value[..bodyLength];
        int check = CheckDigit(body);
        if (value.Length == bodyLength + 1 && value[^1] - '0' != check)
            throw new PdfFormatException("BARCODE-CHECKSUM",
                $"{name} check digit mismatch: value ends with '{value[^1]}' but the computed check digit is '{check}'.");
        string full = body + (char)('0' + check);

        // UPC-A encodes as EAN-13 with a leading zero (parity LLLLLL).
        string ean = upcA ? "0" + full : full;
        var pattern = new StringBuilder(95);
        pattern.Append("101");
        string parity = Parity[ean[0] - '0'];
        for (int i = 0; i < 6; i++)
        {
            int digit = ean[1 + i] - '0';
            pattern.Append(parity[i] == 'L' ? L[digit] : G[digit]);
        }
        pattern.Append("01010");
        for (int i = 0; i < 6; i++)
            pattern.Append(R[ean[7 + i] - '0']);
        pattern.Append("101");

        int leftQuiet = upcA ? 9 : 11;
        int rightQuiet = upcA ? 9 : 7;
        var dark = new bool[leftQuiet + pattern.Length + rightQuiet];
        for (int i = 0; i < pattern.Length; i++)
            dark[leftQuiet + i] = pattern[i] == '1';

        return new BarcodeModules
        {
            Type = upcA ? PdfBarcodeType.UpcA : PdfBarcodeType.Ean13,
            DisplayText = full,
            Width = dark.Length,
            Height = 1,
            Dark = dark,
        };
    }

    /// <summary>GS1 mod-10 check digit for a 12-digit EAN-13 body or 11-digit UPC-A body.</summary>
    internal static int CheckDigit(string body)
    {
        // Weights alternate 1,3 from the left for EAN-13; 3,1 for UPC-A (leading zero).
        int firstWeight = body.Length == 11 ? 3 : 1;
        int sum = 0;
        for (int i = 0; i < body.Length; i++)
            sum += (body[i] - '0') * (i % 2 == 0 ? firstWeight : 4 - firstWeight);
        return (10 - sum % 10) % 10;
    }
}
