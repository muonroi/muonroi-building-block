namespace Muonroi.Pdf.Internal.Layout;

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfInputLimitException/PdfFormatException are the public PDF-contract exception types; consumers catch them directly. Cannot change hierarchy.")]

internal sealed class LayoutEngine
{
    private readonly BoxTreeBuilder _boxTreeBuilder;
    private readonly BlockLayoutEngine _blockEngine;
    private readonly PaginationEngine _paginationEngine;
    private readonly ITextMetrics _textMetrics;

    public LayoutEngine() : this(EstimatedTextMetrics.Instance) { }

    public LayoutEngine(ITextMetrics textMetrics)
    {
        _textMetrics = textMetrics;
        _boxTreeBuilder = new BoxTreeBuilder();
        _blockEngine = new BlockLayoutEngine();
        var tableEngine = new TableLayoutEngine(_blockEngine, _blockEngine.InlineEngine);
        _blockEngine.TableEngine = tableEngine;
        var flexEngine = new FlexLayoutEngine(_blockEngine);
        _blockEngine.FlexEngine = flexEngine;
        var gridEngine = new GridLayoutEngine(_blockEngine);
        _blockEngine.GridEngine = gridEngine;
        _paginationEngine = new PaginationEngine();
    }

    internal static void CheckPageLimit(long pageCount, PdfConfigs.PdfLimits limits)
    {
        if (pageCount > limits.MaxPages)
            throw new PdfInputLimitException("PAGE-MAX-PAGES", "MaxPages", pageCount, limits.MaxPages);
    }

    public IPositionedPageList Layout(
        IStyledDocument doc,
        PdfRenderOptions options,
        PdfConfigs.PdfLimits limits,
        CancellationToken ct)
    {
        var pass1 = RunLayout(doc, options, totalPages: 0);

        CheckPageLimit(pass1.PageCount, limits);
        ct.ThrowIfCancellationRequested();

        if (!pass1.HasPageCounters) return pass1;
        var pages = RunLayout(doc, options, totalPages: pass1.PageCount);
        CheckPageLimit(pages.PageCount, limits);
        return pages;
    }

    public async Task<IPositionedPageList> LayoutAsync(
        IStyledDocument doc,
        PdfRenderOptions options,
        PdfConfigs.PdfLimits limits,
        bool allowModernLayout,
        IFontResolver? fontResolver,
        IResourceResolver? imageResolver,
        IImageDecoder imageDecoder,
        CancellationToken ct,
        RunningContentSpec? running = null,
        IReadOnlySet<int>? additionalCodepoints = null,
        int pageNumberOffset = 0,
        int? totalPagesOverride = null,
        IReadOnlyList<IFontFallbackProvider>? fontFallbackProviders = null)
    {
        TrueTypeTextMetrics? realMetrics = null;
        IReadOnlyDictionary<string, Lazy<ReadOnlyMemory<byte>>> fontBytesMap = new Dictionary<string, Lazy<ReadOnlyMemory<byte>>>();
        TrueTypeFontCollection? fontCollection = null;

        if (fontResolver != null)
        {
            var fontPipeline = new FontPipeline();
            (realMetrics, fontBytesMap, fontCollection) = await fontPipeline.ResolveAsync(
                doc, fontResolver, limits, ct, fontFallbackProviders).ConfigureAwait(false);
        }

        IReadOnlyDictionary<string, DecodedImage> resolvedImages;
        if (imageResolver != null)
        {
            var imagePipeline = new ImagePipeline();
            // Phase 13: also resolve images referenced by running header/footer fragments.
            IReadOnlyList<IStyledDocument>? runningDocs = CollectRunningDocs(running);
            resolvedImages = await imagePipeline.ResolveAsync(doc, runningDocs, imageResolver, imageDecoder, limits, ct, options.ImageWatermark?.Source).ConfigureAwait(false);
        }
        else
        {
            resolvedImages = new Dictionary<string, DecodedImage>();
        }

        LayoutEngine engineToUse = fontResolver != null && realMetrics != null
            ? new LayoutEngine(realMetrics)
            : this;

        var pass1 = engineToUse.RunLayout(doc, options, totalPages: 0, resolvedImages, running, allowModernLayout, pageNumberOffset);

        CheckPageLimit(pass1.PageCount, limits);
        ct.ThrowIfCancellationRequested();

        // Merged documents (RenderMultiPageAsync) pass the whole document's page count so
        // counter(pages) is global; a standalone document uses its own pass-1 count.
        // Without counter tokens the total cannot change any measured width.
        var pages = pass1.HasPageCounters
            ? engineToUse.RunLayout(doc, options, totalPagesOverride ?? pass1.PageCount,
                resolvedImages, running, allowModernLayout, pageNumberOffset)
            : pass1;
        CheckPageLimit(pages.PageCount, limits);

        if (options.Watermark is { } watermark && !string.IsNullOrWhiteSpace(watermark.Text))
            engineToUse.StampWatermark(pages, options, watermark);

        if (options.ImageWatermark is { } image)
            StampImageWatermark(pages, options, image, resolvedImages);

        var embeddedFonts = new List<EmbeddedFontInfo>();
        if (fontResolver != null && fontBytesMap.Count > 0 && fontCollection != null)
        {
            var nativeFaces = options.PreferNativeFontStyles ? NativeFontBinding.Bind(pages, fontCollection) : null;
            var collector = new GlyphCollector();
            // Glyph collection shapes complex text with the exact face bytes that
            // will be subset per family (native-style binding resolves variant
            // faces from the collection instead). Counts diffed against each
            // subset's CpToNewGid below are the missing-glyph diagnostic input;
            // shaped runs report their own missing clusters separately.
            GlyphCollectionResult collection = collector.CollectAll(
                pages, fontCollection, nativeFaces is null ? fontBytesMap : null);
            IReadOnlyDictionary<string, IReadOnlyDictionary<int, int>> collectedCounts =
                collection.Counts;
            IReadOnlyDictionary<string, IReadOnlySet<int>> usedCodepoints =
                collection.UsedCodepoints;

            // AcroForm appearance text (field default values / drop-down options) is
            // not part of the laid-out document, so its glyphs would be missing from
            // every subset and the writer would fall back to Helvetica/WinAnsi
            // (Vietnamese defaults rendered as '?'). Union them into each family.
            if (additionalCodepoints is { Count: > 0 })
            {
                var merged = new Dictionary<string, IReadOnlySet<int>>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, IReadOnlySet<int>> kv in usedCodepoints)
                {
                    var set = new HashSet<int>(kv.Value);
                    set.UnionWith(additionalCodepoints);
                    merged[kv.Key] = set;
                }
                usedCodepoints = merged;
            }

            // Builds the EmbeddedFontInfo for one family: CBDT color-bitmap fonts
            // extract PNG glyphs (no CID font to subset); other fonts subset with
            // the shaped glyph ids retained alongside the codepoint glyphs.
            EmbeddedFontInfo MakeEmbedded(string family, FontWeight weight,
                Muonroi.Pdf.Abstractions.FontStyle style,
                ReadOnlyMemory<byte> bytes, IReadOnlySet<int> codepoints)
            {
                collection.Shaped.TryGetValue(family, out ShapedGlyphCollection? shaped);
                TrueTypeFontFace? face = TrueTypeFontFace.TryParse(bytes);
                if (face is { IsColorBitmapFont: true })
                {
                    var glyphIds = shaped is not null ? new HashSet<ushort>(shaped.GlyphIds) : new HashSet<ushort>();
                    var cpToGid = new Dictionary<int, ushort>();
                    foreach (int cp in codepoints)
                    {
                        if (face.TryMapCodepointToGid(cp, out ushort gid))
                        {
                            cpToGid[cp] = gid;
                            glyphIds.Add(gid);
                        }
                    }
                    IReadOnlyDictionary<ushort, ColorGlyphImage> colorGlyphs =
                        CbdtColorGlyphs.Extract(face, glyphIds);
                    return new EmbeddedFontInfo(family, weight, style,
                        ReadOnlyMemory<byte>.Empty, codepoints,
                        glyphIds.ToDictionary(g => g, g => g),
                        glyphIds.OrderBy(g => g).ToList(), cpToGid)
                    {
                        SourceBytes = bytes,
                        GlyphLogicalMap = shaped?.GlyphLogical,
                        ColorGlyphs = colorGlyphs,
                    };
                }
                var subsetter = new TrueTypeFontSubsetter();
                FontSubsetResult subset = subsetter.Subset(
                    bytes, codepoints, extraGlyphIds: shaped?.GlyphIds);
                return new EmbeddedFontInfo(family, weight, style,
                    subset.SubsetBytes, codepoints,
                    subset.OldToNewGid, subset.SortedGids, subset.CpToNewGid)
                {
                    SourceBytes = bytes,
                    GlyphLogicalMap = shaped?.GlyphLogical,
                };
            }

            if (nativeFaces is not null)
            {
                foreach (var (family, face) in nativeFaces)
                {
                    if (!usedCodepoints.TryGetValue(family, out var codepoints)) continue;
                    embeddedFonts.Add(MakeEmbedded(family,
                        face.IsBold ? FontWeight.Bold : FontWeight.Normal,
                        face.IsItalic ? Muonroi.Pdf.Abstractions.FontStyle.Italic : Muonroi.Pdf.Abstractions.FontStyle.Normal,
                        face.Bytes, codepoints));
                }
            }
            else
            {
                foreach (var (family, bytes) in fontBytesMap)
                {
                    FontFaceDeclaration? decl = doc.FontFaces.FirstOrDefault(f => f.Family == family);

                    if (decl != null)
                    {
                        // @font-face path: family name is the CSS @font-face name. GlyphCollector
                        // collects under this same name since InlineBox.FontFamily = CSS family.
                        IReadOnlySet<int> codepoints = usedCodepoints.TryGetValue(family, out IReadOnlySet<int>? cp) ? cp : new HashSet<int>();
                        embeddedFonts.Add(MakeEmbedded(
                            decl.Family, decl.Weight, decl.Style, bytes.Value, codepoints));

                        // FONT-ALIAS-01: When a consumer @font-face matches a bundled canonical family
                        // (e.g. "Times New Roman" → Liberation Serif), elements lacking an explicit
                        // font-family still default to the canonical's CSS aliases ("serif"). Without
                        // alias EmbeddedFontInfo entries, cpToNewGidMap["serif"] is empty and the writer
                        // throws "Font GID map missing or empty for family 'serif'". Generate alias
                        // EmbeddedFontInfo entries that share the same bytes but subset against the
                        // codepoints collected under each alias.
                        if (BundledFonts.TryGetFallback(decl.Family, decl.Weight, decl.Style, out _, out string canonical))
                        {
                            foreach (string alias in BundledFonts.GetAliasesForCanonical(canonical))
                            {
                                if (string.Equals(alias, decl.Family, StringComparison.OrdinalIgnoreCase))
                                    continue; // already handled above

                                if (!usedCodepoints.TryGetValue(alias, out IReadOnlySet<int>? aliasCp) || aliasCp.Count == 0)
                                    continue; // alias not referenced by any inline box

                                embeddedFonts.Add(MakeEmbedded(
                                    alias, decl.Weight, decl.Style, bytes.Value, aliasCp));
                            }
                        }
                    }
                    else
                    {
                        // No @font-face declaration. The family may be a canonical bundled font name
                        // (e.g. "Liberation Serif") registered by FontPipeline as a fallback.
                        // GlyphCollector collects under the CSS alias names that InlineBox uses
                        // (e.g. "Times New Roman", "serif"), NOT under the canonical name.
                        // For each CSS alias that was actually used (has collected codepoints), produce
                        // a separate EmbeddedFontInfo keyed by the alias so OwnedPdfWriter's
                        // cpToNewGidMap lookup by inline.FontFamily resolves correctly.
                        // Bundled fonts are always embeddable — @font-face is NOT a precondition.
                        string[] aliases = BundledFonts.GetAliasesForCanonical(family);
                        if (aliases.Length == 0)
                        {
                            // A provider fallback family (no @font-face, not bundled): subset
                            // and embed only when itemization actually resolved text to it.
                            // An unused fallback face never reaches the PDF.
                            if (!usedCodepoints.TryGetValue(family, out IReadOnlySet<int>? fallbackCp)
                                || fallbackCp.Count == 0)
                                continue;

                            TrueTypeFontFace? fallbackFace =
                                fontCollection.TryGet(family, out var fallbackFamily)
                                    ? fallbackFamily.Resolve(bold: false, italic: false)
                                    : null;
                            embeddedFonts.Add(MakeEmbedded(
                                family,
                                fallbackFace is { IsBold: true }
                                    ? Muonroi.Pdf.Abstractions.FontWeight.Bold
                                    : Muonroi.Pdf.Abstractions.FontWeight.Normal,
                                fallbackFace is { IsItalic: true }
                                    ? Muonroi.Pdf.Abstractions.FontStyle.Italic
                                    : Muonroi.Pdf.Abstractions.FontStyle.Normal,
                                bytes.Value, fallbackCp));
                            continue;
                        }

                        foreach (string alias in aliases)
                        {
                            if (!usedCodepoints.TryGetValue(alias, out IReadOnlySet<int>? aliasCodepoints)
                                || aliasCodepoints.Count == 0)
                            {
                                // This alias was not referenced by any inline box; skip.
                                continue;
                            }

                            embeddedFonts.Add(MakeEmbedded(
                                alias,
                                Muonroi.Pdf.Abstractions.FontWeight.Normal,
                                Muonroi.Pdf.Abstractions.FontStyle.Normal,
                                bytes.Value, aliasCodepoints));
                        }
                    }
                }
            }

            // Authoritative missing-glyph check (always-on): shaped collected codepoints that
            // no subset for their family maps will render as .notdef. Additional (form-field)
            // codepoints are unioned into subsets above but are not shaped document text, so
            // they are not diffed here.
            var missingList = new List<MissingGlyph>(
                MissingGlyphDiagnostics.Find(collectedCounts, embeddedFonts));
            // Shaped runs: clusters whose glyph is .notdef, plus color glyphs with
            // no CBDT bitmap (they extract via /ActualText but paint nothing).
            foreach ((string family, ShapedGlyphCollection shaped) in collection.Shaped)
            {
                foreach ((int cp, int count) in shaped.MissingCounts)
                    missingList.Add(new MissingGlyph(family, cp, count));
            }
            foreach (EmbeddedFontInfo font in embeddedFonts)
            {
                if (font.ColorGlyphs is null ||
                    !collection.Shaped.TryGetValue(font.Family, out ShapedGlyphCollection? shaped))
                    continue;
                foreach (ushort gid in shaped.GlyphIds)
                {
                    if (gid == 0 || font.ColorGlyphs.ContainsKey(gid) ||
                        !shaped.GlyphLogical.TryGetValue(gid, out int[]? cluster))
                        continue;
                    foreach (int cp in cluster)
                    {
                        if (!FontTextShaping.IsIgnorableForMissingGlyph(cp) &&
                            !missingList.Any(m => m.Family == font.Family && m.Codepoint == cp))
                            missingList.Add(new MissingGlyph(font.Family, cp, 1));
                    }
                }
            }
            missingList.Sort(static (a, b) =>
            {
                int byFamily = string.CompareOrdinal(a.Family, b.Family);
                return byFamily != 0 ? byFamily : a.Codepoint.CompareTo(b.Codepoint);
            });
            IReadOnlyList<MissingGlyph> missingGlyphs = missingList;
            pages.MissingGlyphs = missingGlyphs;
            pages.Diagnostics = MissingGlyphDiagnostics.ToViolations(missingGlyphs);
            if (options.ThrowOnMissingGlyphs && missingGlyphs.Count > 0)
            {
                throw new PdfFormatException(
                    "FONT-MISSING-GLYPH",
                    "Missing glyphs (no glyph in the resolved font; would render as .notdef): " +
                    MissingGlyphDiagnostics.Describe(missingGlyphs) +
                    ". Supply a font covering these codepoints via @font-face/FontResolver, " +
                    "or disable PdfRenderOptions.ThrowOnMissingGlyphs to render with warnings.");
            }
        }

        pages.EmbeddedFonts = embeddedFonts;
        pages.Images = resolvedImages;

        return pages;
    }

    private static void StampImageWatermark(PositionedPageList pages, PdfRenderOptions options,
        PdfImageWatermark mark, IReadOnlyDictionary<string, DecodedImage> images)
    {
        if (!float.IsFinite(mark.WidthMm) || mark.WidthMm <= 0 || !float.IsFinite(mark.Opacity)
            || mark.Opacity is < 0 or > 1 || string.IsNullOrWhiteSpace(mark.Source))
            throw new PdfFormatException("WATERMARK-IMAGE", "An image source, positive width and opacity in [0,1] are required.");
        if (!images.TryGetValue(mark.Source, out var image))
            throw new PdfFormatException("WATERMARK-IMAGE", "The watermark image could not be resolved.");

        var (width, height) = GetPageDimensions(options);
        float zoom = PageZoom.Of(options);
        float ratio = (float)image.Height / image.Width;
        float w = Math.Min((float)(mark.WidthMm * Units.MmToPt), 0.9f * Math.Min(width, height / ratio));
        float h = w * ratio;
        var rect = new Rect((width - w) / (2 * zoom), (height - h) / (2 * zoom), w / zoom, h / zoom);
        var box = new ReplacedBox { Src = mark.Source, Opacity = mark.Opacity };
        foreach (var page in pages.Pages)
            page.Elements.Insert(0, new PositionedElement { Source = box, PageIndex = page.PageIndex, Position = rect });
    }

    private void StampWatermark(PositionedPageList pages, PdfRenderOptions options, PdfWatermark mark)
    {
        if (!float.IsFinite(mark.FontSizePt) || mark.FontSizePt <= 0 || !float.IsFinite(mark.AngleDegrees))
            throw new PdfFormatException("WATERMARK-FORMAT", "Use a positive font size and a finite rotation.");
        string text = mark.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var (width, height) = GetPageDimensions(options);
        float zoom = PageZoom.Of(options);
        width /= zoom;
        height /= zoom;
        const string family = "serif";
        float emWidth = FontTextShaping.Codepoints(text).Sum(cp => _textMetrics.GetCodepointWidth(cp, family, 1f, false, false));
        double radians = mark.AngleDegrees * Math.PI / 180;
        double cos = Math.Cos(radians), sin = Math.Sin(radians);
        double maxSize = Math.Min(width / (Math.Abs(cos) * emWidth + Math.Abs(sin)),
            height / (Math.Abs(sin) * emWidth + Math.Abs(cos)));
        float size = Math.Min(mark.FontSizePt / zoom, (float)(0.9 * maxSize));
        var label = new InlineBox
        {
            Text = text, FontFamily = family, FontSize = size, Color = mark.Color,
            HasTransform = true, TransformGroup = new TransformGroup { Matrix = [cos, sin, -sin, cos, 0, 0] }
        };
        float lineWidth = size * emWidth;
        var rect = new Rect((width - lineWidth) / 2, (height - size) / 2, lineWidth, size);
        foreach (var page in pages.Pages)
            page.Elements.Insert(0, new PositionedElement { Source = label, RenderedText = text,
                PageIndex = page.PageIndex, Position = rect });
    }

    private PositionedPageList RunLayout(IStyledDocument doc, PdfRenderOptions options, int totalPages, IReadOnlyDictionary<string, DecodedImage>? resolvedImages = null, RunningContentSpec? running = null, bool allowModernLayout = false, int pageNumberOffset = 0)
    {
        // Zoom: lay out on a virtual page of (physical / zoom); the writer scales it back, so
        // physical page size and margins are preserved while CSS lengths shrink or grow.
        float zoom = PageZoom.Of(options);
        var (physicalWidthPt, physicalHeightPt) = GetPageDimensions(options);
        float pageWidthPt = physicalWidthPt / zoom;
        float pageHeightPt = physicalHeightPt / zoom;
        var margins = ResolveMargins(options, doc.PageRule);
        if (!PageZoom.IsIdentity(zoom))
            margins = new PdfMargins(margins.TopMm / zoom, margins.RightMm / zoom, margins.BottomMm / zoom, margins.LeftMm / zoom);

        float topMarginPt = (float)(margins.TopMm * Units.MmToPt);
        float bottomMarginPt = (float)(margins.BottomMm * Units.MmToPt);
        float leftMarginPt = (float)(margins.LeftMm * Units.MmToPt);
        float rightMarginPt = (float)(margins.RightMm * Units.MmToPt);

        // Phase 13: render running header/footer columns first. Their measured band heights can
        // expand the effective margins — body is pushed below the header band / above the footer
        // band so the two never overlap (locked decision: HeightMm grows the margin).
        RenderedRunningContent? rc = BuildRunningContent(
            running, pageWidthPt, pageHeightPt, leftMarginPt, rightMarginPt, topMarginPt, bottomMarginPt,
            totalPages, resolvedImages, zoom);

        float effectiveTopPt = topMarginPt;
        float effectiveBottomPt = bottomMarginPt;
        if (rc is not null)
        {
            if (rc.HeaderBandPt > effectiveTopPt) effectiveTopPt = rc.HeaderBandPt;
            if (rc.FooterBandPt > effectiveBottomPt) effectiveBottomPt = rc.FooterBandPt;
        }

        float pageBodyHeight = pageHeightPt - effectiveTopPt - effectiveBottomPt;
        float availableWidth = pageWidthPt - leftMarginPt - rightMarginPt;

        var rootBox = _boxTreeBuilder.Build(doc.Root, resolvedImages, allowModernLayout);
        List<BoxNode>? fixedBoxes = DetachFixed(rootBox, null);

        var context = new LayoutContext
        {
            PageWidth = pageWidthPt,
            PageHeight = pageHeightPt,
            AvailableWidth = availableWidth,
            // Body content is laid out in 0-based continuous body-space; PaginationEngine adds the
            // top margin per physical page via localY. Starting at topMarginPt double-counted the
            // top margin (content pushed down one margin on page 0, and tall single-page content
            // spuriously broke to page 2 — the G8 blank-first-page bug).
            CurrentY = 0f,
            CurrentPageIndex = 0,
            TotalPages = totalPages,
            TextMetrics = _textMetrics,
            PageMargins = margins
        };

        var elements = new List<PositionedElement>();
        _blockEngine.Layout(rootBox, context, elements, 0, isRoot: true);

        var paginated = _paginationEngine.Paginate(
            elements,
            pageBodyHeight,
            effectiveTopPt,
            effectiveBottomPt,
            pageWidthPt,
            pageHeightPt,
            totalPages,
            rc,
            context.TableHeaders,
            context.RepeatRows,
            pageNumberOffset,
            ownsElements: true);

        if (fixedBoxes is not null && paginated is PositionedPageList pageList)
            StampFixed(pageList, fixedBoxes, context, availableWidth, pageBodyHeight, effectiveTopPt);
        // visibility:hidden/collapse keeps layout space but does not paint (and is
        // not extracted/tagged). Filtering after pagination preserves page breaks;
        // descendants that re-declared visibility:visible carry their own value.
        if (paginated is PositionedPageList visiblePages)
            foreach (PositionedPage page in visiblePages.Pages)
                page.Elements.RemoveAll(e => e.Source.Visibility is "hidden" or "collapse");
        return paginated;
    }

    // position:fixed boxes leave the flow; print repeats them on every page (as WebKit does).
    private static List<BoxNode>? DetachFixed(BoxNode node, List<BoxNode>? found)
    {
        List<BoxNode> children = node.Children;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            if (children[i].Position == "fixed")
            {
                (found ??= new List<BoxNode>()).Insert(0, children[i]);
                children.RemoveAt(i);
            }
            else
            {
                found = DetachFixed(children[i], found);
            }
        }
        return found;
    }

    // Lay the fixed boxes out once against the page area (the box inside the margins) and paint
    // them on every page, above the in-flow content like other positioned boxes.
    private void StampFixed(PositionedPageList pages, List<BoxNode> fixedBoxes, LayoutContext body,
        float availableWidth, float pageBodyHeight, float effectiveTopPt)
    {
        var pageArea = new BlockBox { Position = "relative", Width = availableWidth, Height = pageBodyHeight };
        foreach (BoxNode box in fixedBoxes)
        {
            box.Position = "absolute";
            pageArea.Children.Add(box);
        }

        var ctx = new LayoutContext
        {
            PageWidth = body.PageWidth,
            PageHeight = body.PageHeight,
            AvailableWidth = availableWidth,
            CurrentY = 0f,
            TotalPages = body.TotalPages,
            TextMetrics = body.TextMetrics,
            PageMargins = body.PageMargins,
        };
        var placed = new List<PositionedElement>();
        _blockEngine.Layout(pageArea, ctx, placed, 0);
        placed.RemoveAll(e => ReferenceEquals(e.Source, pageArea));

        foreach (PositionedPage page in pages.Pages)
        {
            foreach (PositionedElement el in placed)
            {
                page.Elements.Add(new PositionedElement
                {
                    Source = el.Source,
                    RenderedText = el.RenderedText,
                    FontFamily = el.FontFamily,
                    Bold = el.Bold,
                    Italic = el.Italic,
                    Position = new Rect(el.Position.X, el.Position.Y + effectiveTopPt, el.Position.Width, el.Position.Height),
                    PageIndex = page.PageIndex,
                });
            }
        }
    }

    // Phase 13: lay out each header/footer column fragment with the SAME text metrics as the body,
    // offset into its column third, and measure the tallest band. Returns null when no running
    // content is configured. The elements are stamped per page by PaginationEngine.
    private static IReadOnlyList<IStyledDocument>? CollectRunningDocs(RunningContentSpec? spec)
    {
        if (spec is null) return null;
        var docs = new List<IStyledDocument>(6);
        void Add(IStyledDocument? d) { if (d is not null) docs.Add(d); }
        Add(spec.HeaderLeft); Add(spec.HeaderCenter); Add(spec.HeaderRight);
        Add(spec.FooterLeft); Add(spec.FooterCenter); Add(spec.FooterRight);
        return docs.Count > 0 ? docs : null;
    }

    private RenderedRunningContent? BuildRunningContent(
        RunningContentSpec? spec,
        float pageWidthPt,
        float pageHeightPt,
        float leftMarginPt,
        float rightMarginPt,
        float topMarginPt,
        float bottomMarginPt,
        int totalPages,
        IReadOnlyDictionary<string, DecodedImage>? resolvedImages,
        float zoom = 1f, int pageNumber = 0)
    {
        if (spec is null || (!spec.HasHeader && !spec.HasFooter)) return null;

        float contentWidth = pageWidthPt - leftMarginPt - rightMarginPt;
        if (contentWidth <= 0f) contentWidth = pageWidthPt;
        float colWidth = contentWidth / 3f;

        var rc = new RenderedRunningContent
        {
            HeaderShowLine = spec.HeaderShowLine,
            FooterShowLine = spec.FooterShowLine,
            LineColor = spec.LineColor,
            ContentLeftPt = leftMarginPt,
            ContentWidthPt = contentWidth,
        };

        float xLeft = leftMarginPt;
        float xCenter = leftMarginPt + colWidth;
        float xRight = leftMarginPt + 2f * colWidth;

        float hMax = 0f;
        hMax = Math.Max(hMax, RenderColumnInto(rc.HeaderElements, spec.HeaderLeft, xLeft, spec.HeaderFullWidth ? contentWidth : colWidth, pageWidthPt, totalPages, resolvedImages, pageNumber));
        hMax = Math.Max(hMax, RenderColumnInto(rc.HeaderElements, spec.HeaderCenter, xCenter, colWidth, pageWidthPt, totalPages, resolvedImages, pageNumber));
        hMax = Math.Max(hMax, RenderColumnInto(rc.HeaderElements, spec.HeaderRight, xRight, colWidth, pageWidthPt, totalPages, resolvedImages, pageNumber));
        // HeightMm is a physical reservation; layout runs in the zoomed virtual space.
        rc.HeaderBandPt = Math.Max(spec.HeaderHeightPt / zoom, hMax);
        if (spec.HeaderSpacingPt is float headerSpacing && rc.HeaderElements.Count > 0)
        {
            // wkhtmltopdf header spacing: the header ends `gap` above the body, inside the top
            // margin. The body moves down only when the header and the gap do not fit there.
            float gap = headerSpacing / zoom;
            float bodyTop = Math.Max(topMarginPt, Math.Max(spec.HeaderHeightPt / zoom, hMax + gap));
            rc.HeaderOffsetPt = bodyTop - gap - hMax;
            rc.HeaderRuleBottomPt = bodyTop - gap;
            rc.HeaderBandPt = bodyTop;
        }

        float fMax = 0f;
        fMax = Math.Max(fMax, RenderColumnInto(rc.FooterElements, spec.FooterLeft, xLeft, spec.FooterFullWidth ? contentWidth : colWidth, pageWidthPt, totalPages, resolvedImages, pageNumber));
        fMax = Math.Max(fMax, RenderColumnInto(rc.FooterElements, spec.FooterCenter, xCenter, colWidth, pageWidthPt, totalPages, resolvedImages, pageNumber));
        fMax = Math.Max(fMax, RenderColumnInto(rc.FooterElements, spec.FooterRight, xRight, colWidth, pageWidthPt, totalPages, resolvedImages, pageNumber));
        rc.FooterBandPt = Math.Max(spec.FooterHeightPt / zoom, fMax);
        if (spec.FooterSpacingPt is float footerSpacing && rc.FooterElements.Count > 0)
        {
            // The footer starts `gap` below the body, inside the bottom margin.
            float gap = footerSpacing / zoom;
            rc.FooterBandPt = Math.Max(bottomMarginPt, Math.Max(spec.FooterHeightPt / zoom, fMax + gap));
            rc.FooterOffsetPt = gap;
        }

        // Reserve the maximum band for pagination. Lay out the printed value
        // before aligning the line when page digits change across the document.
        if (pageNumber == 0 && totalPages > 1 &&
            rc.HeaderElements.Concat(rc.FooterElements).Any(e =>
                e.RenderedText?.Contains("counter(page)", StringComparison.Ordinal) == true))
        {
            rc.ForPage = number => BuildRunningContent(spec, pageWidthPt, pageHeightPt, leftMarginPt,
                rightMarginPt, topMarginPt, bottomMarginPt, totalPages, resolvedImages, zoom, number) ?? rc;
        }
        return rc;
    }

    private float RenderColumnInto(
        List<PositionedElement> dest,
        IStyledDocument? colDoc,
        float xOffset,
        float colWidth,
        float pageWidthPt,
        int totalPages,
        IReadOnlyDictionary<string, DecodedImage>? resolvedImages, int pageNumber)
    {
        if (colDoc is null) return 0f;

        // First-cut deferral (Phase 18): running header/footer columns never enable modern layout.
        // Flex inside @page running content degrades to block (allowModernLayout: false). Running
        // content has no flex use-case today; documented in 18-02-SUMMARY.md.
        var rootBox = _boxTreeBuilder.Build(colDoc.Root, resolvedImages, allowModernLayout: false);
        if (pageNumber > 0)
            ResolvePageTokens(rootBox, pageNumber, totalPages);
        var ctx = new LayoutContext
        {
            PageWidth = pageWidthPt,
            PageHeight = 100000f, // effectively unbounded — running content never paginates
            AvailableWidth = colWidth,
            CurrentY = 0f,
            CurrentPageIndex = 0,
            TotalPages = totalPages,
            TextMetrics = _textMetrics,
            PageMargins = PdfMargins.Zero,
        };

        var els = new List<PositionedElement>();
        _blockEngine.Layout(rootBox, ctx, els, 0, isRoot: true);

        float height = 0f;
        foreach (var e in els)
        {
            e.Position = new Rect(e.Position.X + xOffset, e.Position.Y, e.Position.Width, e.Position.Height);
            dest.Add(e);
            float bottom = e.Position.Y + e.Position.Height;
            if (bottom > height) height = bottom;
        }
        return height;
    }

    private static void ResolvePageTokens(BoxNode node, int page, int total)
    {
        if (node is InlineBox inline)
            inline.Text = PaginationEngine.SubstituteCounters(inline.Text, page, total);
        foreach (var child in node.Children)
            ResolvePageTokens(child, page, total);
    }

    internal static (float Width, float Height) GetPageDimensions(PdfRenderOptions options)
    {
        var (w, h) = PdfPageSizeDimensions.Get(options.PageSize);
        return options.Orientation == PdfOrientation.Landscape ? (h, w) : (w, h);
    }

    // Decision 3: options.Margins wins if explicitly set (differs from Default10mm);
    // otherwise @page margins apply; finally fall back to Default10mm.
    private static PdfMargins ResolveMargins(PdfRenderOptions options, IPageRule? pageRule)
    {
        if (options.Margins != PdfMargins.Default10mm)
            return options.Margins;
        if (pageRule != null)
            return pageRule.Margins;
        return PdfMargins.Default10mm;
    }
}
