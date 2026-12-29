namespace Muonroi.Pdf.Internal.Font;

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfInputLimitException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003",
    Justification = "Internal PDF pipeline helper is instantiated without DI; Debug.WriteLine is a DEBUG-only trace for unresolved fonts, compiled out in Release.")]
internal sealed class FontPipeline
{
    // Only embedded resources are shared across documents. Registration is cheap,
    // and each face is read and parsed once on first use, including concurrent renders.
    private static readonly (string Family, bool Bold, bool Italic, Lazy<ReadOnlyMemory<byte>> Bytes,
        Lazy<TrueTypeFontFace?> Face)[] BundledFaces = BundledFonts.AllVariants()
        .Select(v => (v.Family, v.Weight >= FontWeight.Bold, v.Style == Muonroi.Pdf.Abstractions.FontStyle.Italic,
            v.Bytes, new Lazy<TrueTypeFontFace?>(() => TrueTypeFontFace.TryParse(v.Bytes.Value))))
        .ToArray();

    // Registration order is candidate precedence for a family+variant slot (first wins in the
    // collection): author @font-face declarations first, then provider fallback faces, then
    // bundled Liberation. Fallback faces are registered eagerly so itemization can test their
    // coverage, but they are only subset/embedded when text actually resolves to them (the
    // subset loop in LayoutEngine keys off collected codepoints per resolved family).
    //
    // Known limitation: the collection holds one face per family+variant and fontBytesMap one
    // byte blob per family, so same-family unicode-range slices with *different* font files
    // cannot each keep their own bytes — coverage/restrictions union across slices, the first
    // slice's face wins in the collection, and the last resolved slice's bytes win in
    // fontBytesMap. Slices that resolve to the same bytes (the common resolver behaviour)
    // work exactly; distinct-file slicing needs per-slice collection identity (future work).
    internal async Task<(TrueTypeTextMetrics TextMetrics, IReadOnlyDictionary<string, Lazy<ReadOnlyMemory<byte>>> FontBytesMap, TrueTypeFontCollection Collection)> ResolveAsync(
        IStyledDocument doc,
        IFontResolver resolver,
        PdfConfigs.PdfLimits limits,
        CancellationToken ct,
        IReadOnlyList<IFontFallbackProvider>? fallbackProviders = null)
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
        var fontBytesMap = new Dictionary<string, Lazy<ReadOnlyMemory<byte>>>(StringComparer.Ordinal);

        // unicode-range restrictions per family (union across slices/variants). A family with
        // any unrestricted registration is unrestricted overall.
        var restricted = new Dictionary<string, List<UnicodeRange>>(StringComparer.OrdinalIgnoreCase);
        var unrestricted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void NoteRanges(string family, IReadOnlyList<UnicodeRange>? ranges)
        {
            if (ranges is not { Count: > 0 })
            {
                unrestricted.Add(family);
                return;
            }
            if (!restricted.TryGetValue(family, out List<UnicodeRange>? list))
                restricted[family] = list = new List<UnicodeRange>();
            list.AddRange(ranges);
        }

        var declaredFamilies = new List<string>();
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
            fontBytesMap[decl.Family] = new(bytes.Value);
            declaredFamilies.Add(decl.Family);
            NoteRanges(decl.Family, decl.UnicodeRanges);

            if (addedFamily is not null &&
                BundledFonts.TryGetFallback(decl.Family, decl.Weight, decl.Style, out _, out string canonical))
            {
                foreach (string alias in BundledFonts.GetAliasesForCanonical(canonical))
                {
                    collection.RegisterAlias(alias, addedFamily);
                }
            }
        }

        // Provider fallback faces, in provider order then face order. fontBytesMap keeps the
        // first bytes per family, so an author @font-face for the same family wins over a
        // provider face; collection variant slots are likewise first-wins.
        var fallbackFamilies = new List<string>();
        var fallbackSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (fallbackProviders is not null)
        {
            foreach (IFontFallbackProvider provider in fallbackProviders)
            {
                ct.ThrowIfCancellationRequested();
                foreach (FontFallbackFace face in provider.GetFallbackFaces())
                {
                    if (string.IsNullOrWhiteSpace(face.Family) || face.Bytes.IsEmpty)
                        continue;

                    bool isBold = face.Weight >= FontWeight.Bold;
                    bool isItalic = face.Style == Muonroi.Pdf.Abstractions.FontStyle.Italic
                                 || face.Style == Muonroi.Pdf.Abstractions.FontStyle.Oblique;

                    if (collection.Add(face.Bytes, face.Family, isBold, isItalic) is null)
                    {
                        Debug.WriteLine($"[FontPipeline] Fallback face not parseable: {face.Family}");
                        continue;
                    }

                    fontBytesMap.TryAdd(face.Family, new(face.Bytes));
                    NoteRanges(face.Family, face.Ranges);
                    if (fallbackSeen.Add(face.Family))
                        fallbackFamilies.Add(face.Family);
                }
            }
        }

        // Register all three Liberation families as fallbacks for templates that reference
        // standard CSS family names (Times New Roman, Arial, Courier New, etc.) without @font-face.
        // Only author declarations suppress a bundled family; a provider face that happens to
        // share a canonical/alias name fills its variant slot but bundled variants still load.
        var registeredCanonicalFamilies = new HashSet<string>(
            declaredFamilies.Select(k =>
                BundledFonts.TryGetFallback(k, FontWeight.Normal, Muonroi.Pdf.Abstractions.FontStyle.Normal, out _, out string canon)
                    ? canon : k),
            StringComparer.OrdinalIgnoreCase);

        foreach (var (family, bold, italic, bytes, face) in BundledFaces)
        {
            if (registeredCanonicalFamilies.Contains(family)) continue;
            var addedFamily = collection.GetOrCreate(family);
            addedFamily.SetVariant(face, bold, italic);
            fontBytesMap.TryAdd(family, bytes);
            foreach (string alias in BundledFonts.GetAliasesForCanonical(family))
                collection.RegisterAlias(alias, addedFamily);
        }

        var rangeRestrictions = new Dictionary<string, IReadOnlyList<UnicodeRange>>(
            StringComparer.OrdinalIgnoreCase);
        foreach ((string family, List<UnicodeRange> ranges) in restricted)
        {
            if (!unrestricted.Contains(family))
                rangeRestrictions[family] = ranges;
        }

        return (new TrueTypeTextMetrics(collection, fallbackFamilies, rangeRestrictions),
            fontBytesMap, collection);
    }
}
