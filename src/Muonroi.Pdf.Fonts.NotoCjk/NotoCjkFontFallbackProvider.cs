// Noto Sans SC © The Noto Project Authors — SIL Open Font License 1.1 (OFL-1.1).
// https://fonts.google.com/noto/specimen/Noto+Sans+SC — see OFL.txt in this package.
// Bundled as embedded resources; no linking required by OFL.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;

namespace Muonroi.Pdf.Fonts.NotoCjk;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// <see cref="IFontFallbackProvider"/> backed by the embedded Noto Sans SC Regular and
/// Bold TrueType fonts (SIL OFL-1.1, ~21 MB total). Faces are restricted to CJK Unicode
/// blocks, so they are only candidates for CJK codepoints the document's own
/// <c>font-family</c> stack does not cover; a face is subset and embedded only when text
/// actually resolves to it. Coverage is Simplified Chinese first: shared Han codepoints
/// render with SC glyph variants, which may differ from TC/JP/KR conventions; kana and
/// hangul are not claimed. Thread-safe and NativeAOT-compatible.
/// </summary>
public sealed class NotoCjkFontFallbackProvider : IFontFallbackProvider
{
    /// <summary>Canonical font family name for Noto Sans SC.</summary>
    public const string FamilyName = "Noto Sans SC";

    /// <summary>CJK Unicode blocks this provider claims.</summary>
    public static IReadOnlyList<UnicodeRange> UnicodeRanges { get; } =
    [
        new(0x2E80, 0x2FFF), // CJK Radicals / Kangxi / Ideographic Description
        new(0x3000, 0x303F), // CJK Symbols and Punctuation
        new(0x31C0, 0x31EF), // CJK Strokes
        new(0x3300, 0x33FF), // CJK Compatibility
        new(0x3400, 0x4DBF), // CJK Unified Ideographs Extension A
        new(0x4E00, 0x9FFF), // CJK Unified Ideographs
        new(0xF900, 0xFAFF), // CJK Compatibility Ideographs
        new(0xFE30, 0xFE6F), // CJK Compatibility Forms / Small Form Variants
        new(0xFF00, 0xFFEF), // Halfwidth and Fullwidth Forms
        new(0x20000, 0x2FA1F), // CJK Unified Ideographs Extension B+ / Compatibility Supplement
    ];

    private static readonly Lazy<ReadOnlyMemory<byte>> Regular = CreateLoader("NotoSansSC-Regular.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> Bold = CreateLoader("NotoSansSC-Bold.ttf");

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
        string resourceName = $"Muonroi.Pdf.Fonts.NotoCjk.Resources.{filename}";
        Assembly asm = typeof(NotoCjkFontFallbackProvider).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new PdfFormatException(
                "FONT-RESOURCE-MISSING",
                $"Embedded Noto Sans SC font resource '{resourceName}' was not found in assembly '{asm.GetName().Name}'.");
        }

        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        return new ReadOnlyMemory<byte>(ms.ToArray());
    }
}
