// Liberation Fonts © Red Hat, Inc. — SIL Open Font License 1.1 (OFL-1.1).
// https://github.com/liberationfonts/liberation-fonts
// Bundled as embedded resources; no linking required by OFL.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Abstractions.Exceptions;

namespace Muonroi.Pdf.Fonts.Liberation;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// <see cref="IFontResolver"/> backed by the embedded Liberation Sans, Liberation Serif, and
/// Liberation Mono TrueType fonts (SIL OFL-1.1), resolving canonical Liberation names as well as
/// standard CSS generic families (<c>sans-serif</c>, <c>serif</c>, <c>monospace</c>) and classic
/// metric-compatible aliases (<c>Arial</c>, <c>Helvetica</c>, <c>Times New Roman</c>, <c>Courier New</c>).
/// Thread-safe and NativeAOT-compatible.
/// </summary>
public sealed class LiberationFontResolver : IFontResolver
{
    /// <summary>Canonical font family name for Liberation Sans.</summary>
    public const string FamilySans = "Liberation Sans";

    /// <summary>Canonical font family name for Liberation Serif.</summary>
    public const string FamilySerif = "Liberation Serif";

    /// <summary>Canonical font family name for Liberation Mono.</summary>
    public const string FamilyMono = "Liberation Mono";

    private static readonly string[] SansAliases =
        [FamilySans, "sans-serif", "Arial", "Helvetica", "Verdana"];

    private static readonly string[] SerifAliases =
        [FamilySerif, "serif", "Times New Roman", "Times", "Georgia"];

    private static readonly string[] MonoAliases =
        [FamilyMono, "monospace", "Courier New", "Courier"];

    private static readonly Lazy<ReadOnlyMemory<byte>> SansRegular = CreateLoader("LiberationSans-Regular.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> SansBold = CreateLoader("LiberationSans-Bold.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> SansItalic = CreateLoader("LiberationSans-Italic.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> SansBoldItalic = CreateLoader("LiberationSans-BoldItalic.ttf");

    private static readonly Lazy<ReadOnlyMemory<byte>> SerifRegular = CreateLoader("LiberationSerif-Regular.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> SerifBold = CreateLoader("LiberationSerif-Bold.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> SerifItalic = CreateLoader("LiberationSerif-Italic.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> SerifBoldItalic = CreateLoader("LiberationSerif-BoldItalic.ttf");

    private static readonly Lazy<ReadOnlyMemory<byte>> MonoRegular = CreateLoader("LiberationMono-Regular.ttf");
    private static readonly Lazy<ReadOnlyMemory<byte>> MonoBold = CreateLoader("LiberationMono-Bold.ttf");

    private readonly IFontResolver? _fallback;

    /// <summary>
    /// Initializes a new <see cref="LiberationFontResolver"/> with an optional fallback resolver
    /// invoked for font families not covered by the bundled Liberation set.
    /// </summary>
    /// <param name="fallback">
    /// Optional fallback <see cref="IFontResolver"/> queried when <paramref name="fallback"/> is non-null
    /// and a requested family does not match any Liberation family or CSS alias.
    /// </param>
    public LiberationFontResolver(IFontResolver? fallback = null)
    {
        _fallback = fallback;
    }

    /// <inheritdoc />
    public ValueTask<ReadOnlyMemory<byte>?> ResolveAsync(FontRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (TryResolveEmbedded(request, out ReadOnlyMemory<byte> bytes))
            return new ValueTask<ReadOnlyMemory<byte>?>(bytes);

        if (_fallback is not null)
            return _fallback.ResolveAsync(request, cancellationToken);

        return new ValueTask<ReadOnlyMemory<byte>?>((ReadOnlyMemory<byte>?)null);
    }

    private static bool TryResolveEmbedded(FontRequest request, out ReadOnlyMemory<byte> bytes)
    {
        string family = request.Family.Trim().Trim('"', '\'');
        if (family.Length == 0)
        {
            bytes = default;
            return false;
        }

        bool isBold = request.Weight >= FontWeight.Bold;
        bool isItalic = request.Style == FontStyle.Italic || request.Style == FontStyle.Oblique;

        if (MatchesAny(family, SansAliases))
        {
            bytes = (isBold, isItalic) switch
            {
                (false, false) => SansRegular.Value,
                (true, false) => SansBold.Value,
                (false, true) => SansItalic.Value,
                (true, true) => SansBoldItalic.Value
            };
            return true;
        }

        if (MatchesAny(family, SerifAliases))
        {
            bytes = (isBold, isItalic) switch
            {
                (false, false) => SerifRegular.Value,
                (true, false) => SerifBold.Value,
                (false, true) => SerifItalic.Value,
                (true, true) => SerifBoldItalic.Value
            };
            return true;
        }

        if (MatchesAny(family, MonoAliases))
        {
            bytes = isBold ? MonoBold.Value : MonoRegular.Value;
            return true;
        }

        bytes = default;
        return false;
    }

    private static Lazy<ReadOnlyMemory<byte>> CreateLoader(string filename) =>
        new(() => LoadResource(filename), LazyThreadSafetyMode.ExecutionAndPublication);

    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
        Justification = "Standalone OSS package — throws PdfFormatException from Muonroi.Pdf.Abstractions instead of MException to preserve zero Muonroi.Core dependencies.")]
    private static ReadOnlyMemory<byte> LoadResource(string filename)
    {
        string resourceName = $"Muonroi.Pdf.Fonts.Liberation.Resources.{filename}";
        Assembly asm = typeof(LiberationFontResolver).Assembly;
        using Stream? stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new PdfFormatException(
                "FONT-RESOURCE-MISSING",
                $"Embedded Liberation font resource '{resourceName}' was not found in assembly '{asm.GetName().Name}'.");
        }

        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        return new ReadOnlyMemory<byte>(ms.ToArray());
    }

    private static bool MatchesAny(string family, string[] aliases)
    {
        foreach (string alias in aliases)
        {
            if (string.Equals(family, alias, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
