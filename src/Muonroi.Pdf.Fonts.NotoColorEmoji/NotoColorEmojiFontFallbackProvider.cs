// Noto Color Emoji © The Noto Project Authors / Google LLC — SIL Open Font License 1.1 (OFL-1.1).
// See OFL.txt in this package. Bundled as embedded resources; no linking required by OFL.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;

namespace Muonroi.Pdf.Fonts.NotoColorEmoji;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// <see cref="IFontFallbackProvider"/> backed by the embedded Noto Color Emoji
/// CBDT/CBLC bitmap font (SIL OFL-1.1, ~11 MB, single Regular face — color
/// emoji have no bold). Faces claim the emoji/symbol Unicode blocks, so they
/// are only candidates for emoji codepoints the document's own
/// <c>font-family</c> stack does not cover. Muonroi.Pdf shapes ZWJ sequences,
/// flags, skin tones and keycaps to single glyphs and paints the CBDT PNG
/// strikes as image XObjects with <c>/ActualText</c> for extraction; only
/// glyphs actually used are embedded. Thread-safe and NativeAOT-compatible.
/// </summary>
public sealed class NotoColorEmojiFontFallbackProvider : IFontFallbackProvider
{
    /// <summary>Canonical font family name for Noto Color Emoji.</summary>
    public const string FamilyName = "Noto Color Emoji";

    /// <summary>Emoji and symbol Unicode blocks this provider claims (same set as the
    /// monochrome NotoEmoji pack). Keycap bases are deliberately not claimed:
    /// they stay in the document font unless a keycap sequence is shaped as a
    /// whole.</summary>
    public static IReadOnlyList<UnicodeRange> UnicodeRanges { get; } =
    [
        new(0x203C, 0x203C), // double exclamation mark
        new(0x2049, 0x2049), // exclamation question mark
        new(0x2122, 0x2122), // trade mark sign
        new(0x2139, 0x2139), // information source
        new(0x2194, 0x21AA), // arrows used as emoji
        new(0x231A, 0x231B), // watch, hourglass
        new(0x2328, 0x2328), // keyboard
        new(0x23CF, 0x23CF), // eject button
        new(0x23E9, 0x23F3), // media-control symbols
        new(0x23F8, 0x23FA), // pause/stop/record
        new(0x24C2, 0x24C2), // circled M
        new(0x25AA, 0x25AB), // small squares
        new(0x25B6, 0x25B6), // play button
        new(0x25C0, 0x25C0), // reverse button
        new(0x25FB, 0x25FE), // medium squares
        new(0x2600, 0x27BF), // Miscellaneous Symbols + Dingbats
        new(0x2934, 0x2935), // curved arrows
        new(0x2B00, 0x2BFF), // Miscellaneous Symbols and Arrows
        new(0x3030, 0x3030), // wavy dash
        new(0x303D, 0x303D), // part alternation mark
        new(0x3297, 0x3297), // circled ideograph congratulation
        new(0x3299, 0x3299), // circled ideograph secret
        new(0x1F000, 0x1FAFF), // astral emoji blocks
    ];

    private static readonly Lazy<ReadOnlyMemory<byte>> Regular = CreateLoader("NotoColorEmoji.ttf");

    private static readonly Lazy<IReadOnlyList<FontFallbackFace>> Faces = new(
        () =>
        [
            new FontFallbackFace(FamilyName, FontWeight.Normal, FontStyle.Normal, Regular.Value, UnicodeRanges),
        ],
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <inheritdoc />
    public IReadOnlyList<FontFallbackFace> GetFallbackFaces() => Faces.Value;

    private static Lazy<ReadOnlyMemory<byte>> CreateLoader(string filename) =>
        new(() => LoadResource(filename), LazyThreadSafetyMode.ExecutionAndPublication);

    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
        Justification = "Standalone OSS package — throws PdfFormatException from Muonroi.Pdf.Abstractions instead of MException to preserve zero Muonroi.Core dependencies.")]
    private static ReadOnlyMemory<byte> LoadResource(string filename)
    {
        string resourceName = $"Muonroi.Pdf.Fonts.NotoColorEmoji.Resources.{filename}";
        Assembly asm = typeof(NotoColorEmojiFontFallbackProvider).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new PdfFormatException(
                "FONT-RESOURCE-MISSING",
                $"Embedded Noto Color Emoji font resource '{resourceName}' was not found in assembly '{asm.GetName().Name}'.");
        }

        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        return new ReadOnlyMemory<byte>(ms.ToArray());
    }
}
