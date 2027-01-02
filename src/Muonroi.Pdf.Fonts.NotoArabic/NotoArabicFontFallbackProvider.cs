// Noto Naskh Arabic © The Noto Project Authors — SIL Open Font License 1.1 (OFL-1.1).
// https://github.com/notofonts/arabic — see OFL.txt in this package / repository directory.
// Bundled as embedded resources; no linking required by OFL.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;

namespace Muonroi.Pdf.Fonts.NotoArabic;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// <see cref="IFontFallbackProvider"/> backed by the embedded Noto Naskh Arabic Regular and
/// Bold TrueType fonts (SIL OFL-1.1). Faces are restricted to the Arabic Unicode blocks, so
/// they are only candidates for Arabic codepoints the document's own <c>font-family</c> stack
/// does not cover; a face is subset and embedded only when text actually resolves to it.
/// Thread-safe and NativeAOT-compatible.
/// </summary>
public sealed class NotoArabicFontFallbackProvider : IFontFallbackProvider
{
    /// <summary>Canonical font family name for Noto Naskh Arabic.</summary>
    public const string FamilyName = "Noto Naskh Arabic";

    /// <summary>
    /// Arabic Unicode blocks this provider claims: Arabic, Arabic Supplement,
    /// Arabic Extended-B, Arabic Extended-A, Arabic Presentation Forms-A and
    /// Arabic Presentation Forms-B (the presentation forms are what Arabic shaping
    /// produces, so they must be claimable for the shaped glyphs to resolve here).
    /// </summary>
    public static IReadOnlyList<UnicodeRange> UnicodeRanges { get; } =
    [
        new(0x0600, 0x06FF), // Arabic
        new(0x0750, 0x077F), // Arabic Supplement
        new(0x0870, 0x089F), // Arabic Extended-B
        new(0x08A0, 0x08FF), // Arabic Extended-A
        new(0xFB50, 0xFDFF), // Arabic Presentation Forms-A
        new(0xFE70, 0xFEFF), // Arabic Presentation Forms-B
    ];

    private static readonly Lazy<ReadOnlyMemory<byte>> Regular = CreateLoader("NotoNaskhArabic-Regular.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> Bold = CreateLoader("NotoNaskhArabic-Bold.ttf");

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
        string resourceName = $"Muonroi.Pdf.Fonts.NotoArabic.Resources.{filename}";
        Assembly asm = typeof(NotoArabicFontFallbackProvider).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new PdfFormatException(
                "FONT-RESOURCE-MISSING",
                $"Embedded Noto Naskh Arabic font resource '{resourceName}' was not found in assembly '{asm.GetName().Name}'.");
        }

        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        return new ReadOnlyMemory<byte>(ms.ToArray());
    }
}
