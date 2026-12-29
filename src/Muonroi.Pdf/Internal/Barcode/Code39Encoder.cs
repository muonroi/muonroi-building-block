namespace Muonroi.Pdf.Internal.Barcode;

/// <summary>
/// Code 39 encoder (ISO/IEC 16388). Supported characters: digits, upper-case letters
/// (lower-case input is upper-cased), and <c>- . $ / + %</c> and space. Start/stop
/// <c>*</c> is added automatically; no mod-43 check character is emitted. Wide elements
/// are 2 modules, narrow 1, with a 1-module inter-character gap and 10-module quiet zones.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
internal static class Code39Encoder
{
    private const int QuietZone = 10;
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ-. $/+%";

    // Nine elements per character (bar, space, ..., bar); 'w' = wide (2 modules), 'n' = narrow.
    private static readonly string[] Patterns =
    [
        "nnnwwnwnn", "wnnwnnnnw", "nnwwnnnnw", "wnwwnnnnn", "nnnwwnnnw",
        "wnnwwnnnn", "nnwwwnnnn", "nnnwnnwnw", "wnnwnnwnn", "nnwwnnwnn",
        "wnnnnwnnw", "nnwnnwnnw", "wnwnnwnnn", "nnnnwwnnw", "wnnnwwnnn",
        "nnwnwwnnn", "nnnnnwwnw", "wnnnnwwnn", "nnwnnwwnn", "nnnnwwwnn",
        "wnnnnnnww", "nnwnnnnww", "wnwnnnnwn", "nnnnwnnww", "wnnnwnnwn",
        "nnwnwnnwn", "nnnnnnwww", "wnnnnnwwn", "nnwnnnwwn", "nnnnwnwwn",
        "wwnnnnnnw", "nwwnnnnnw", "wwwnnnnnn", "nwnnwnnnw", "wwnnwnnnn",
        "nwwnwnnnn", "nwnnnnwnw", "wwnnnnwnn", "nwwnnnwnn", "nwnwnwnnn",
        "nwnwnnnwn", "nwnnnwnwn", "nnnwnwnwn",
    ];

    private const string StarPattern = "nwnnwnwnn";

    public static BarcodeModules Encode(string value)
    {
        string normalized = value.ToUpperInvariant();
        foreach (char c in normalized)
        {
            if (!Alphabet.Contains(c))
                throw new PdfFormatException("BARCODE-VALUE",
                    $"Code 39 value contains unsupported character '{c}'; supported characters are 0-9, A-Z, and - . $ / + % and space.");
        }

        // Each character: 3 wide + 6 narrow elements = 12 modules, plus 1-module gap.
        int charCount = normalized.Length + 2; // start/stop stars
        int width = QuietZone * 2 + charCount * 12 + (charCount - 1);
        var dark = new bool[width];
        int x = QuietZone;
        x = AppendPattern(dark, x, StarPattern);
        foreach (char c in normalized)
        {
            x++; // inter-character gap
            x = AppendPattern(dark, x, Patterns[Alphabet.IndexOf(c)]);
        }
        x++;
        AppendPattern(dark, x, StarPattern);

        return new BarcodeModules
        {
            Type = PdfBarcodeType.Code39,
            DisplayText = normalized,
            Width = width,
            Height = 1,
            Dark = dark,
        };
    }

    private static int AppendPattern(bool[] dark, int x, string pattern)
    {
        bool bar = true;
        foreach (char element in pattern)
        {
            int run = element == 'w' ? 2 : 1;
            if (bar)
                for (int i = 0; i < run; i++)
                    dark[x + i] = true;
            x += run;
            bar = !bar;
        }
        return x;
    }
}
