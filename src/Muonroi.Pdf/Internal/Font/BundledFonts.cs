// Liberation Fonts © Red Hat, Inc. — SIL Open Font License 1.1 (OFL-1.1).
// https://github.com/liberationfonts/liberation-fonts
// Bundled as embedded resources; no linking required by OFL.

using System.Reflection;

namespace Muonroi.Pdf.Internal.Font;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// Static registry of Liberation Font embedded bytes and CSS family-name mapping.
/// Provides fallback fonts for templates that reference standard CSS families
/// (Times New Roman, Arial, Courier New, etc.) without @font-face declarations.
/// </summary>
internal static class BundledFonts
{
    // Canonical Liberation family names.
    internal const string FamilySans = "Liberation Sans";
    internal const string FamilySerif = "Liberation Serif";
    internal const string FamilyMono = "Liberation Mono";

    // CSS family names that map to each Liberation family (case-insensitive).
    private static readonly string[] SansAliases =
        ["Arial", "Helvetica", "Verdana", "sans-serif", FamilySans];

    private static readonly string[] SerifAliases =
        ["Times New Roman", "Times", "Georgia", "serif", FamilySerif];

    private static readonly string[] MonoAliases =
        ["Courier New", "Courier", "monospace", FamilyMono];

    /// <summary>
    /// True when the Liberation TTF embedded resources are compiled into <c>Muonroi.Pdf.dll</c>
    /// (controlled by MSBuild property <c>PdfEmbedBundledFonts</c>, default <c>true</c>).
    /// </summary>
    internal static bool AreBundledFontsEmbedded { get; } =
        typeof(BundledFonts).Assembly.GetManifestResourceStream(
            "Muonroi.Pdf.Internal.Font.Resources.LiberationSans-Regular.ttf") is not null;

    // Lazy-loaded font bytes per variant.
    private static readonly Lazy<ReadOnlyMemory<byte>> _sansRegular = new(() => Load("LiberationSans-Regular.ttf"));
    private static readonly Lazy<ReadOnlyMemory<byte>> _sansBold = new(() => Load("LiberationSans-Bold.ttf"));
    private static readonly Lazy<ReadOnlyMemory<byte>> _sansItalic = new(() => Load("LiberationSans-Italic.ttf"));
    private static readonly Lazy<ReadOnlyMemory<byte>> _sansBoldItalic = new(() => Load("LiberationSans-BoldItalic.ttf"));

    private static readonly Lazy<ReadOnlyMemory<byte>> _serifRegular = new(() => Load("LiberationSerif-Regular.ttf"));
    private static readonly Lazy<ReadOnlyMemory<byte>> _serifBold = new(() => Load("LiberationSerif-Bold.ttf"));
    private static readonly Lazy<ReadOnlyMemory<byte>> _serifItalic = new(() => Load("LiberationSerif-Italic.ttf"));
    private static readonly Lazy<ReadOnlyMemory<byte>> _serifBoldItalic = new(() => Load("LiberationSerif-BoldItalic.ttf"));

    private static readonly Lazy<ReadOnlyMemory<byte>> _monoRegular = new(() => Load("LiberationMono-Regular.ttf"));
    private static readonly Lazy<ReadOnlyMemory<byte>> _monoBold = new(() => Load("LiberationMono-Bold.ttf"));

    private static ReadOnlyMemory<byte> Load(string filename)
    {
        string resourceName = $"Muonroi.Pdf.Internal.Font.Resources.{filename}";
        Assembly asm = typeof(BundledFonts).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
#pragma warning disable MSTD0001
            throw new InvalidOperationException(
                $"Embedded resource '{resourceName}' not found (FONT-RESOURCE-MISSING). Ensure the TTF file is marked as EmbeddedResource.");
#pragma warning restore MSTD0001
        }
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>
    /// Returns true and populated <paramref name="bytes"/> / <paramref name="canonicalFamily"/>
    /// if the CSS family name maps to a bundled Liberation font. Returns false for unrecognized
    /// families (caller keeps its own default).
    /// </summary>
    internal static bool TryGetFallback(
        string cssFamilyName,
        FontWeight weight,
        FontStyle style,
        out ReadOnlyMemory<byte> bytes,
        out string canonicalFamily)
    {
        if (!AreBundledFontsEmbedded)
        {
            bytes = default;
            canonicalFamily = string.Empty;
            return false;
        }
        string[] aliases;
        Lazy<ReadOnlyMemory<byte>>[] variants;
        string canon;

        if (MatchesAny(cssFamilyName, SerifAliases))
        {
            canon = FamilySerif;
            aliases = SerifAliases;
            variants = [_serifRegular, _serifBold, _serifItalic, _serifBoldItalic];
        }
        else if (MatchesAny(cssFamilyName, SansAliases))
        {
            canon = FamilySans;
            aliases = SansAliases;
            variants = [_sansRegular, _sansBold, _sansItalic, _sansBoldItalic];
        }
        else if (MatchesAny(cssFamilyName, MonoAliases))
        {
            canon = FamilyMono;
            aliases = MonoAliases;
            variants = [_monoRegular, _monoBold, _monoRegular, _monoBold]; // no italic for Mono
        }
        else
        {
            bytes = default;
            canonicalFamily = string.Empty;
            return false;
        }

        _ = aliases; // suppress unused warning; kept for documentation
        canonicalFamily = canon;

        // Select variant by weight + style. Variants order: [Regular, Bold, Italic, BoldItalic].
        bool isBold = weight >= FontWeight.Bold;
        bool isItalic = style == FontStyle.Italic || style == FontStyle.Oblique;

        bytes = (isBold, isItalic) switch
        {
            (false, false) => variants[0].Value,
            (true, false) => variants[1].Value,
            (false, true) => variants[2].Value,
            (true, true) => variants[3].Value,
        };

        return true;
    }

    /// <summary>Enumerate resources without loading unused font data.</summary>
    internal static IEnumerable<(string Family, FontWeight Weight, FontStyle Style, Lazy<ReadOnlyMemory<byte>> Bytes)> AllVariants()
    {
        if (!AreBundledFontsEmbedded)
            yield break;
        // Liberation Sans
        yield return (FamilySans, FontWeight.Normal, FontStyle.Normal, _sansRegular);
        yield return (FamilySans, FontWeight.Bold, FontStyle.Normal, _sansBold);
        yield return (FamilySans, FontWeight.Normal, FontStyle.Italic, _sansItalic);
        yield return (FamilySans, FontWeight.Bold, FontStyle.Italic, _sansBoldItalic);

        // Liberation Serif
        yield return (FamilySerif, FontWeight.Normal, FontStyle.Normal, _serifRegular);
        yield return (FamilySerif, FontWeight.Bold, FontStyle.Normal, _serifBold);
        yield return (FamilySerif, FontWeight.Normal, FontStyle.Italic, _serifItalic);
        yield return (FamilySerif, FontWeight.Bold, FontStyle.Italic, _serifBoldItalic);

        // Liberation Mono
        yield return (FamilyMono, FontWeight.Normal, FontStyle.Normal, _monoRegular);
        yield return (FamilyMono, FontWeight.Bold, FontStyle.Normal, _monoBold);
    }

    /// <summary>
    /// Returns all CSS alias names for a given canonical Liberation family name,
    /// including the canonical name itself. Used by LayoutEngine to aggregate GlyphCollector
    /// codepoints collected under CSS alias names (e.g. "Times New Roman") when only the
    /// canonical name (e.g. "Liberation Serif") appears as a fontBytesMap key.
    /// Returns an empty array for unrecognised canonical names.
    /// </summary>
    internal static string[] GetAliasesForCanonical(string canonicalFamily) => canonicalFamily switch
    {
        FamilySerif => [FamilySerif, .. SerifAliases],
        FamilySans  => [FamilySans, .. SansAliases],
        FamilyMono  => [FamilyMono, .. MonoAliases],
        _           => []
    };

    /// <summary>Canonical Liberation family for a CSS alias, or null.</summary>
    internal static string? CanonicalForAlias(string alias)
    {
        foreach (string canonical in new[] { FamilySerif, FamilySans, FamilyMono })
        {
            if (GetAliasesForCanonical(canonical).Any(
                    a => string.Equals(a, alias, StringComparison.OrdinalIgnoreCase)))
                return canonical;
        }
        return null;
    }

    private static bool MatchesAny(string name, string[] aliases) =>
        aliases.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
}
