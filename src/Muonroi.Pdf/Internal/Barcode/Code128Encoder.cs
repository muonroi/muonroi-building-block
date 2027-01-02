namespace Muonroi.Pdf.Internal.Barcode;

/// <summary>
/// Code 128 encoder (ISO/IEC 15417) with automatic code-set B/C selection: a shortest-path
/// search over (position, code set) minimizes the codeword count, so digit runs are packed
/// two-per-codeword in set C while other printable ASCII (32-126) uses set B. Control
/// characters are rejected. Includes start, mod-103 checksum, stop, and 10-module quiet zones.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
internal static class Code128Encoder
{
    private const int QuietZone = 10;
    private const int StartB = 104;
    private const int StartC = 105;
    private const int CodeB = 100; // switch to B (from C)
    private const int CodeC = 99;  // switch to C (from B)

    // Bar/space widths for codeword values 0-106 (stop = 106, 13 modules).
    private static readonly string[] Widths =
    [
        "212222", "222122", "222221", "121223", "121322", "131222", "122213", "122312", "132212", "221213",
        "221312", "231212", "112232", "122132", "122231", "113222", "123122", "123221", "223211", "221132",
        "221231", "213212", "223112", "312131", "311222", "321122", "321221", "312212", "322112", "322211",
        "212123", "212321", "232121", "111323", "131123", "131321", "112313", "132113", "132311", "211313",
        "231113", "231311", "112133", "112331", "132131", "113123", "113321", "133121", "313121", "211331",
        "231131", "213113", "213311", "213131", "311123", "311321", "331121", "312113", "312311", "332111",
        "314111", "221411", "431111", "111224", "111422", "121124", "121421", "141122", "141221", "112214",
        "112412", "122114", "122411", "142112", "142211", "241211", "221114", "413111", "241112", "134111",
        "111242", "121142", "121241", "114212", "124112", "124211", "411212", "421112", "421211", "212141",
        "214121", "412121", "111143", "111341", "131141", "114113", "114311", "411113", "411311", "113141",
        "114131", "311141", "411131", "211412", "211214", "211232", "2331112",
    ];

    public static BarcodeModules Encode(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < 32 || c > 126)
                throw new PdfFormatException("BARCODE-VALUE",
                    $"Code 128 value contains unsupported character U+{(int)c:X4} at index {i}; only printable ASCII (32-126) is supported.");
        }

        int[] codewords = EncodeCodewords(value);
        int width = QuietZone * 2 + codewords.Sum(cw => Widths[cw].Sum(ch => ch - '0'));
        var dark = new bool[width];
        int x = QuietZone;
        foreach (int cw in codewords)
        {
            bool bar = true;
            foreach (char w in Widths[cw])
            {
                int run = w - '0';
                if (bar)
                    for (int i = 0; i < run; i++)
                        dark[x + i] = true;
                x += run;
                bar = !bar;
            }
        }

        return new BarcodeModules
        {
            Type = PdfBarcodeType.Code128,
            DisplayText = value,
            Width = width,
            Height = 1,
            Dark = dark,
        };
    }

    /// <summary>Start + data/switch + checksum + stop codewords. Test seam.</summary>
    internal static int[] EncodeCodewords(string value)
    {
        int n = value.Length;
        // dp[pos, set] = min codewords to encode value[pos..] starting in set (0=B, 1=C),
        // excluding the start codeword. Transitions emit 1 codeword each.
        var dp = new int[n + 2, 2];
        for (int pos = n - 1; pos >= 0; pos--)
        {
            bool pair = pos + 1 < n && char.IsAsciiDigit(value[pos]) && char.IsAsciiDigit(value[pos + 1]);
            // From B: emit one character, or switch to C and emit a digit pair.
            dp[pos, 0] = 1 + dp[pos + 1, 0];
            if (pair)
                dp[pos, 0] = Math.Min(dp[pos, 0], 2 + dp[pos + 2, 1]);
            // From C: emit a digit pair, or switch to B and emit one character.
            dp[pos, 1] = 2 + dp[pos + 1, 0];
            if (pair)
                dp[pos, 1] = Math.Min(dp[pos, 1], 1 + dp[pos + 2, 1]);
        }

        var result = new List<int>(n + 3);
        int set = dp[0, 1] < dp[0, 0] ? 1 : 0; // prefer B on ties
        result.Add(set == 1 ? StartC : StartB);
        int p = 0;
        while (p < n)
        {
            bool pair = p + 1 < n && char.IsAsciiDigit(value[p]) && char.IsAsciiDigit(value[p + 1]);
            if (set == 0)
            {
                // Switch only when strictly shorter, to avoid gratuitous switches.
                if (pair && 2 + dp[p + 2, 1] < 1 + dp[p + 1, 0])
                {
                    result.Add(CodeC);
                    set = 1;
                }
                else
                {
                    result.Add(value[p] - 32);
                    p++;
                }
            }
            else
            {
                if (pair && 1 + dp[p + 2, 1] <= 2 + dp[p + 1, 0])
                {
                    result.Add((value[p] - '0') * 10 + (value[p + 1] - '0'));
                    p += 2;
                }
                else
                {
                    result.Add(CodeB);
                    set = 0;
                }
            }
        }

        int checksum = result[0];
        for (int i = 1; i < result.Count; i++)
            checksum += i * result[i];
        result.Add(checksum % 103);
        result.Add(106); // stop
        return result.ToArray();
    }
}
