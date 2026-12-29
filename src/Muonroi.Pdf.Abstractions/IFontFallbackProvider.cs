namespace Muonroi.Pdf.Abstractions;

/// <summary>
/// An inclusive Unicode codepoint range, as in a CSS <c>unicode-range</c> descriptor
/// (e.g. <c>U+0600-06FF</c> for Arabic, <c>U+4E2D</c> for a single codepoint,
/// <c>U+4??</c> for the wildcard form U+0400–U+04FF).
/// </summary>
public readonly record struct UnicodeRange
{
    /// <summary>Creates a range; both bounds must be Unicode scalar values and start ≤ end.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
        Justification = "Standalone OSS package — idiomatic .NET ArgumentOutOfRangeException for value-object misuse.")]
    public UnicodeRange(int start, int end)
    {
        if (start is < 0 or > 0x10FFFF || start is >= 0xD800 and <= 0xDFFF)
            throw new ArgumentOutOfRangeException(nameof(start), start, "Start must be a Unicode scalar value.");
        if (end is < 0 or > 0x10FFFF || end is >= 0xD800 and <= 0xDFFF)
            throw new ArgumentOutOfRangeException(nameof(end), end, "End must be a Unicode scalar value.");
        if (end < start)
            throw new ArgumentOutOfRangeException(nameof(end), end, "End must not be before start.");
        Start = start;
        End = end;
    }

    /// <summary>First codepoint in the range (inclusive).</summary>
    public int Start { get; }

    /// <summary>Last codepoint in the range (inclusive).</summary>
    public int End { get; }

    /// <summary>True when <paramref name="codepoint"/> lies inside this range.</summary>
    public bool Contains(int codepoint) => codepoint >= Start && codepoint <= End;

    /// <summary>
    /// Parses one CSS <c>unicode-range</c> item: <c>U+XXXX</c>, <c>U+XXXX-YYYY</c>, or the
    /// trailing-wildcard form <c>U+XX??</c> (each <c>?</c> wildcards one hex digit).
    /// The <c>U+</c> prefix is case-insensitive and optional.
    /// </summary>
    public static bool TryParse(string? text, out UnicodeRange range)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string s = (text ?? string.Empty).Trim();
        if (s.Length >= 2 && (s[0] == 'U' || s[0] == 'u') && s[1] == '+')
            s = s.Substring(2);
        if (s.Length == 0 || s.Length > 13)
            return false;

        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            if (!TryParseHex(s.Substring(0, dash), out int start) ||
                !TryParseHex(s.Substring(dash + 1), out int end))
                return false;
            if (!IsScalar(start) || !IsScalar(end) || end < start)
                return false;
            range = new UnicodeRange(start, end);
            return true;
        }

        int wildcards = 0;
        while (wildcards < s.Length && s[s.Length - wildcards - 1] == '?')
            wildcards++;
        if (wildcards > 0)
        {
            string prefix = s.Substring(0, s.Length - wildcards);
            if (prefix.Length == 0 || prefix.Length + wildcards > 6 ||
                !TryParseHex(prefix, out int head))
                return false;
            int start = head << (wildcards * 4);
            int end = start + (1 << (wildcards * 4)) - 1;
            if (!IsScalar(start) || end > 0x10FFFF)
                return false;
            // A wildcard range may span the surrogate block; clamp the end to a scalar so the
            // range stays constructible (surrogate codepoints never occur as scalar values).
            if (end >= 0xD800 && end <= 0xDFFF)
                end = 0xD7FF;
            range = new UnicodeRange(start, end);
            return true;
        }

        if (!TryParseHex(s, out int single) || !IsScalar(single))
            return false;
        range = new UnicodeRange(single, single);
        return true;
    }

    private static bool IsScalar(int cp) => cp is >= 0 and <= 0x10FFFF and (< 0xD800 or > 0xDFFF);

    private static bool TryParseHex(string s, out int value)
    {
        value = 0;
        if (s.Length == 0 || s.Length > 6)
            return false;
        foreach (char c in s)
        {
            int digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => -1,
            };
            if (digit < 0)
                return false;
            value = (value << 4) | digit;
        }
        return true;
    }

    /// <inheritdoc />
    public override string ToString() =>
        Start == End ? $"U+{Start:X4}" : $"U+{Start:X4}-{End:X4}";
}

/// <summary>
/// One font face offered as a fallback for codepoints the document's own
/// <c>font-family</c> stack does not cover (e.g. a CJK or Arabic face supplied by an
/// optional font package). Bytes-only, like <see cref="IFontResolver"/>: the engine never
/// receives a file path.
/// </summary>
/// <param name="Family">Family name the face is registered under; also the name reported in
/// missing-glyph diagnostics when this face is selected but still lacks a glyph.</param>
/// <param name="Weight">Weight variant this face provides.</param>
/// <param name="Style">Style variant this face provides.</param>
/// <param name="Bytes">Valid TTF/OTF blob. Only subset and embedded when text actually
/// resolves to this family; an unused fallback face costs nothing in the output.</param>
/// <param name="Ranges">Optional <c>unicode-range</c> restriction: when non-null, the face is
/// only a candidate for codepoints inside one of these ranges, even if its cmap covers more.</param>
public sealed record FontFallbackFace(
    string Family,
    FontWeight Weight,
    FontStyle Style,
    ReadOnlyMemory<byte> Bytes,
    IReadOnlyList<UnicodeRange>? Ranges = null);

/// <summary>
/// Supplies fallback font faces consulted, in provider order, after every family in an
/// element's CSS <c>font-family</c> stack when itemizing text by glyph coverage.
/// Register implementations in DI (multiple providers merge in registration order) or set
/// <see cref="PdfRenderOptions.FontFallbackProvider"/> for a single render.
/// </summary>
/// <remarks>
/// This is the extension point for optional script font packages (CJK, Arabic, Hebrew,
/// Devanagari, emoji, …): the core engine stays small and JS-free, and applications opt in
/// to exactly the scripts they render. Faces are parsed eagerly per render, so providers
/// should return cached byte arrays rather than reading files on every call.
/// </remarks>
public interface IFontFallbackProvider
{
    /// <summary>Fallback faces in candidate order (earlier faces win for a codepoint).</summary>
    IReadOnlyList<FontFallbackFace> GetFallbackFaces();
}
