// Noto Sans KR © The Noto Project Authors / Google LLC — SIL Open Font License 1.1 (OFL-1.1).
// See OFL.txt in this package. Bundled as embedded resources; no linking required by OFL.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;

namespace Muonroi.Pdf.Fonts.NotoSansKR;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// <see cref="IFontFallbackProvider"/> backed by the embedded Noto Sans KR Regular and
/// Bold TrueType fonts (SIL OFL-1.1, ~12 MB total). Faces claim the hangul
/// Unicode blocks (syllables and jamo), so they are only candidates for Korean
/// codepoints the document's own <c>font-family</c> stack does not cover; a face
/// is subset and embedded only when text actually resolves to it. Jamo sequences
/// compose via the font's GSUB ljmo/vjmo/tjmo features during shaping.
/// Thread-safe and NativeAOT-compatible.
/// </summary>
public sealed class NotoSansKrFontFallbackProvider : IFontFallbackProvider
{
    /// <summary>Canonical font family name for Noto Sans KR.</summary>
    public const string FamilyName = "Noto Sans KR";

    /// <summary>Korean hangul Unicode blocks this provider claims.</summary>
    public static IReadOnlyList<UnicodeRange> UnicodeRanges { get; } =
    [
        new(0x1100, 0x11FF), // Hangul Jamo
        new(0x3130, 0x318F), // Hangul Compatibility Jamo
        new(0xA960, 0xA97F), // Hangul Jamo Extended-A
        new(0xAC00, 0xD7A3), // Hangul Syllables
        new(0xD7B0, 0xD7FF), // Hangul Jamo Extended-B
        new(0xFFA0, 0xFFDC), // Halfwidth Hangul
    ];

    private static readonly Lazy<ReadOnlyMemory<byte>> Regular = CreateLoader("NotoSansKR-Regular.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> Bold = CreateLoader("NotoSansKR-Bold.ttf");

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
        string resourceName = $"Muonroi.Pdf.Fonts.NotoSansKR.Resources.{filename}";
        Assembly asm = typeof(NotoSansKrFontFallbackProvider).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new PdfFormatException(
                "FONT-RESOURCE-MISSING",
                $"Embedded Noto Sans KR font resource '{resourceName}' was not found in assembly '{asm.GetName().Name}'.");
        }

        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        return new ReadOnlyMemory<byte>(ms.ToArray());
    }
}
