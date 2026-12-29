// Noto Sans JP © The Noto Project Authors / Google LLC — SIL Open Font License 1.1 (OFL-1.1).
// See OFL.txt in this package. Bundled as embedded resources; no linking required by OFL.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;

namespace Muonroi.Pdf.Fonts.NotoSansJP;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// <see cref="IFontFallbackProvider"/> backed by the embedded Noto Sans JP Regular and
/// Bold TrueType fonts (SIL OFL-1.1, ~11 MB total). Faces claim the kana Unicode
/// blocks (hiragana, katakana, halfwidth katakana, CJK punctuation), so they are
/// only candidates for Japanese kana codepoints the document's own
/// <c>font-family</c> stack does not cover; a face is subset and embedded only
/// when text actually resolves to it. Kanji is deliberately not claimed — use
/// <c>Muonroi.Pdf.Fonts.NotoCjk</c> for Han coverage. Thread-safe and
/// NativeAOT-compatible.
/// </summary>
public sealed class NotoSansJpFontFallbackProvider : IFontFallbackProvider
{
    /// <summary>Canonical font family name for Noto Sans JP.</summary>
    public const string FamilyName = "Noto Sans JP";

    /// <summary>Japanese kana Unicode blocks this provider claims.</summary>
    public static IReadOnlyList<UnicodeRange> UnicodeRanges { get; } =
    [
        new(0x3000, 0x303F), // CJK Symbols and Punctuation
        new(0x3040, 0x309F), // Hiragana
        new(0x30A0, 0x30FF), // Katakana
        new(0x31F0, 0x31FF), // Katakana Phonetic Extensions
        new(0xFF65, 0xFF9F), // Halfwidth Katakana
    ];

    private static readonly Lazy<ReadOnlyMemory<byte>> Regular = CreateLoader("NotoSansJP-Regular.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> Bold = CreateLoader("NotoSansJP-Bold.ttf");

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
        string resourceName = $"Muonroi.Pdf.Fonts.NotoSansJP.Resources.{filename}";
        Assembly asm = typeof(NotoSansJpFontFallbackProvider).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new PdfFormatException(
                "FONT-RESOURCE-MISSING",
                $"Embedded Noto Sans JP font resource '{resourceName}' was not found in assembly '{asm.GetName().Name}'.");
        }

        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        return new ReadOnlyMemory<byte>(ms.ToArray());
    }
}
