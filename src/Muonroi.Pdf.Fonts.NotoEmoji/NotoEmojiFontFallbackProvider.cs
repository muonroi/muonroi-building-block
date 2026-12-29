// Noto Emoji © Google LLC — SIL Open Font License 1.1 (OFL-1.1).
// https://github.com/google/fonts/tree/main/ofl/notoemoji — see OFL.txt in this package /
// repository directory. Bundled as embedded resources; no linking required by OFL.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;

namespace Muonroi.Pdf.Fonts.NotoEmoji;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// <see cref="IFontFallbackProvider"/> backed by the embedded monochrome Noto Emoji Regular
/// and Bold TrueType fonts (SIL OFL-1.1). Faces are restricted to the emoji/symbol Unicode
/// blocks (including the astral-plane emoji blocks), so they are only candidates for emoji
/// codepoints the document's own <c>font-family</c> stack does not cover; a face is subset
/// and embedded only when text actually resolves to it. Glyphs are monochrome outlines —
/// this is not the color (CBDT/COLR) Noto Color Emoji. Thread-safe and NativeAOT-compatible.
/// </summary>
public sealed class NotoEmojiFontFallbackProvider : IFontFallbackProvider
{
    /// <summary>Canonical font family name for Noto Emoji.</summary>
    public const string FamilyName = "Noto Emoji";

    /// <summary>
    /// Emoji and symbol Unicode blocks this provider claims, including the astral-plane
    /// blocks (Emoticons, Transport and Map Symbols, Supplemental Symbols and Pictographs,
    /// Symbols and Pictographs Extended-A, regional indicators for flags, …) and the
    /// BMP symbol ranges emoji commonly live in (Miscellaneous Symbols, Dingbats, …).
    /// Keycap bases (<c>#</c>, <c>*</c>, digits) are deliberately not claimed: they stay in
    /// the document font unless a keycap sequence is shaped as a whole.
    /// </summary>
    public static IReadOnlyList<UnicodeRange> UnicodeRanges { get; } =
    [
        new(0x203C, 0x203C), // double exclamation mark
        new(0x2049, 0x2049), // exclamation question mark
        new(0x2122, 0x2122), // trade mark sign
        new(0x2139, 0x2139), // information source
        new(0x2194, 0x21AA), // arrows used as emoji (↔–↪)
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
        new(0x2600, 0x27BF), // Miscellaneous Symbols + Dingbats (☀ ★ ❤ ✂ …)
        new(0x2934, 0x2935), // curved arrows
        new(0x2B00, 0x2BFF), // Miscellaneous Symbols and Arrows (⭐ ⬛ …)
        new(0x3030, 0x3030), // wavy dash
        new(0x303D, 0x303D), // part alternation mark
        new(0x3297, 0x3297), // circled ideograph congratulation
        new(0x3299, 0x3299), // circled ideograph secret
        new(0x1F000, 0x1FAFF), // astral emoji blocks (🀄 🃏 😀 🚀 🧑 🫠 …)
    ];

    private static readonly Lazy<ReadOnlyMemory<byte>> Regular = CreateLoader("NotoEmoji-Regular.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> Bold = CreateLoader("NotoEmoji-Bold.ttf");

    private static readonly Lazy<IReadOnlyList<FontFallbackFace>> Faces = new(
        () =>
        [
            new FontFallbackFace(FamilyName, FontWeight.Normal, FontStyle.Normal, Regular.Value, UnicodeRanges),
            new FontFallbackFace(FamilyName, FontWeight.Bold, FontStyle.Normal, Bold.Value, UnicodeRanges),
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
        string resourceName = $"Muonroi.Pdf.Fonts.NotoEmoji.Resources.{filename}";
        Assembly asm = typeof(NotoEmojiFontFallbackProvider).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new PdfFormatException(
                "FONT-RESOURCE-MISSING",
                $"Embedded Noto Emoji font resource '{resourceName}' was not found in assembly '{asm.GetName().Name}'.");
        }

        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        return new ReadOnlyMemory<byte>(ms.ToArray());
    }
}
