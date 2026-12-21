namespace Muonroi.Pdf.Internal.Font;

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfInputLimitException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003",
    Justification = "Internal PDF pipeline helper is instantiated without DI; Debug.WriteLine is a DEBUG-only trace for unresolved fonts, compiled out in Release.")]
internal sealed class FontPipeline
{
    // Cache parsed bundled Liberation font faces once per process (immutable, thread-safe).
    private static readonly Lazy<IReadOnlyList<(string Family, FontWeight Weight, Muonroi.Pdf.Abstractions.FontStyle Style, ReadOnlyMemory<byte> Bytes, TrueTypeFontFace? Face)>> _bundledFaces =
        new(() => BundledFonts.AllVariants()
            .Select(v => (v.Family, v.Weight, v.Style, v.Bytes, TrueTypeFontFace.TryParse(v.Bytes)))
            .ToArray());

    internal async Task<(TrueTypeTextMetrics TextMetrics, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> FontBytesMap, TrueTypeFontCollection Collection)> ResolveAsync(
        IStyledDocument doc,
        IFontResolver resolver,
        PdfConfigs.PdfLimits limits,
        CancellationToken ct)
    {
        _ = limits;

        IReadOnlyList<FontFaceDeclaration> fontFaces = doc.FontFaces;

        if (fontFaces.Count > PdfConfigs.PdfLimits.Defaults.MaxFontFiles)
            throw new PdfInputLimitException(
                "FONT-MAX-FILES",
                "MaxFontFiles",
                fontFaces.Count,
                PdfConfigs.PdfLimits.Defaults.MaxFontFiles);

        var collection = new TrueTypeFontCollection();
        var fontBytesMap = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);

        foreach (FontFaceDeclaration decl in fontFaces)
        {
            ct.ThrowIfCancellationRequested();

            FontRequest request = new(decl.Family, decl.Weight, decl.Style);
            ReadOnlyMemory<byte>? bytes = await resolver.ResolveAsync(request, ct).ConfigureAwait(false);

            if (bytes == null)
            {
                Debug.WriteLine($"[FontPipeline] Font not resolved: {decl.Family}");
                continue;
            }

            bool isBold = decl.Weight >= FontWeight.Bold;
            bool isItalic = decl.Style == Muonroi.Pdf.Abstractions.FontStyle.Italic
                         || decl.Style == Muonroi.Pdf.Abstractions.FontStyle.Oblique;

            TrueTypeFontCollection.StyleFamily? addedFamily = collection.Add(
                bytes.Value, decl.Family, isBold, isItalic);
            fontBytesMap[decl.Family] = bytes.Value;

            if (addedFamily is not null &&
                BundledFonts.TryGetFallback(decl.Family, decl.Weight, decl.Style, out _, out string canonical))
            {
                foreach (string alias in BundledFonts.GetAliasesForCanonical(canonical))
                {
                    collection.RegisterAlias(alias, addedFamily);
                }
            }
        }

        // Pre-load all three Liberation families as fallbacks for templates that reference
        // standard CSS family names (Times New Roman, Arial, Courier New, etc.) without @font-face.
        var registeredCanonicalFamilies = new HashSet<string>(
            fontBytesMap.Keys.Select(k =>
                BundledFonts.TryGetFallback(k, FontWeight.Normal, Muonroi.Pdf.Abstractions.FontStyle.Normal, out _, out string canon)
                    ? canon : k),
            StringComparer.OrdinalIgnoreCase);

        foreach (var (family, weight, style, bytes, face) in _bundledFaces.Value)
        {
            if (registeredCanonicalFamilies.Contains(family) || face is null) continue;

            bool isBold = weight >= FontWeight.Bold;
            bool isItalic = style == Muonroi.Pdf.Abstractions.FontStyle.Italic
                         || style == Muonroi.Pdf.Abstractions.FontStyle.Oblique;

            TrueTypeFontCollection.StyleFamily addedFamily = collection.AddFace(face, family, isBold, isItalic);
            fontBytesMap.TryAdd(family, bytes);

            string[] aliases = family switch
            {
                BundledFonts.FamilySerif => ["Times New Roman", "Times", "Georgia", "serif"],
                BundledFonts.FamilySans => ["Arial", "Helvetica", "Verdana", "sans-serif"],
                BundledFonts.FamilyMono => ["Courier New", "Courier", "monospace"],
                _ => []
            };

            foreach (string alias in aliases)
            {
                collection.RegisterAlias(alias, addedFamily);
            }
        }

        return (new TrueTypeTextMetrics(collection), fontBytesMap, collection);
    }
}
