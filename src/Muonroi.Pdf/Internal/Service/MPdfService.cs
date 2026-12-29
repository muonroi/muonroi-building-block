namespace Muonroi.Pdf.Internal.Service;

/// <summary>
/// End-to-end HTML/CSS → PDF orchestrator. Drives parse → cascade → policy → layout → write,
/// enforces the render timeout via a linked <see cref="CancellationTokenSource"/> (PIPE-08),
/// and emits a <c>pdf.render</c> span plus operation/page-count metrics (TEL-02/03/04).
/// Singleton-safe: ambient tenant tagging delegates to <see cref="IPdfTenantResolver"/>.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "Standalone OSS package — uses PdfInputLimitException, PdfPolicyException, and idiomatic .NET InvalidOperationException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003",
    Justification = "Standalone OSS package — uses standard Microsoft.Extensions.Logging.ILogger to avoid Muonroi.Logging coupling.")]
internal sealed class MPdfService(
    IHtmlParser htmlParser,
    ICssCascadeEngine cascadeEngine,
    IPdfCssPolicy cssPolicy,
    IPdfWriter writer,
    IImageDecoder imageDecoder,
    IResourceResolver resourceResolver,
    IOptions<PdfConfigs> configs,
    ILogger<MPdfService>? log = null,
    IFontResolver? fontResolver = null,
    IPdfTenantResolver? tenantResolver = null,
    IEnumerable<IFontFallbackProvider>? fontFallbackProviders = null) : IMPdfService
{
    private readonly IHtmlParser _htmlParser = htmlParser ?? throw new ArgumentNullException(nameof(htmlParser));
    private readonly ICssCascadeEngine _cascadeEngine = cascadeEngine ?? throw new ArgumentNullException(nameof(cascadeEngine));
    private readonly IPdfCssPolicy _cssPolicy = cssPolicy ?? throw new ArgumentNullException(nameof(cssPolicy));
    private readonly IPdfWriter _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    private readonly IImageDecoder _imageDecoder = imageDecoder ?? throw new ArgumentNullException(nameof(imageDecoder));
    private readonly IResourceResolver _resourceResolver = resourceResolver ?? throw new ArgumentNullException(nameof(resourceResolver));
    private readonly ILogger<MPdfService> _log = log ?? NullLogger<MPdfService>.Instance;
    private readonly IFontResolver? _fontResolver = fontResolver;
    // DI-registered fallback providers, merged in registration order after any per-call
    // PdfRenderOptions.FontFallbackProvider.
    private readonly IReadOnlyList<IFontFallbackProvider> _fontFallbackProviders =
        fontFallbackProviders?.ToArray() ?? Array.Empty<IFontFallbackProvider>();
    private readonly IPdfTenantResolver _tenantResolver = tenantResolver ?? NullPdfTenantResolver.Instance;
    private readonly PdfConfigs _configs = (configs ?? throw new ArgumentNullException(nameof(configs))).Value;

    public async Task<PdfRenderResult> RenderAsync(
        string html,
        Stream destination,
        PdfRenderOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(options);

        // T-06-04: size-gate untrusted HTML before parsing — early exit.
        // DefaultEncoding declares the source encoding: validate it and use
        // it for the byte-size gate (the string itself is already decoded).
        int htmlBytes = ResolveEncoding(options).GetByteCount(html);
        if (htmlBytes > _configs.Limits.MaxHtmlBytes)
        {
            throw new PdfInputLimitException(
                "HTML-MAX-BYTES", "MaxHtmlBytes", htmlBytes, _configs.Limits.MaxHtmlBytes);
        }

        // T-06-03 / PIPE-08: linked CTS + timeout. Threaded through every downstream await.
        IPdfCssPolicy effectivePolicy = options.Policy ?? _cssPolicy;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(EffectiveTimeout(effectivePolicy, fragments: 1));

        using Activity? activity = PdfMetrics.Source.StartActivity("pdf.render", ActivityKind.Internal);
        string tenantId = _tenantResolver.GetTenantId() ?? "unknown";
        activity?.SetTag(PdfTelemetryNames.TemplateIdTag, options.TemplateId ?? string.Empty);
        activity?.SetTag(PdfTelemetryNames.TenantIdTag, tenantId);
        if (!string.IsNullOrWhiteSpace(options.CorrelationId))
            activity?.SetTag("pdf.correlation_id", options.CorrelationId);

        var sw = Stopwatch.StartNew();
        try
        {
            IParsedDocument parsed = await _htmlParser.ParseAsync(html, cts.Token).ConfigureAwait(false);
            IStyledDocument styled = await _cascadeEngine.CascadeAsync(parsed, options.UserStyleSheet, cts.Token).ConfigureAwait(false);

            if (styled is not IPdfDocumentContext documentContext)
            {
                throw new InvalidOperationException(
                    "Styled document must implement IPdfDocumentContext for policy validation.");
            }

            PolicyValidationResult policy = await effectivePolicy
                .ValidateAsync(documentContext, cts.Token).ConfigureAwait(false);
            if (!policy.Accepted)
            {
                throw new PdfPolicyException(policy.Violations);
            }

            RunningContentSpec? running = await BuildRunningContentAsync(options, styled.PageRule, cts.Token).ConfigureAwait(false);

            IReadOnlySet<int>? formFieldCodepoints = FormFieldCodepoints(options);
            (IPositionedPageList pages, _) = await LayoutToFitAsync(options, fitted => new LayoutEngine().LayoutAsync(
                styled, fitted, _configs.Limits, _configs.Policy.AllowModernLayout,
                fitted.FontResolver ?? _fontResolver, fitted.ResourceResolver ?? _resourceResolver, _imageDecoder, cts.Token, running,
                formFieldCodepoints, fontFallbackProviders: FallbackProvidersFor(fitted))).ConfigureAwait(false);

            // Placeholder-anchored form fields resolve against the final
            // pagination; absolute fields pass through unchanged.
            PdfRenderOptions effectiveOptions = pages is PositionedPageList positioned
                ? FormFieldAnchorResolver.Resolve(options, positioned)
                : options;

            long byteCount = await _writer.WriteAsync(pages, effectiveOptions, destination, cts.Token).ConfigureAwait(false);
            sw.Stop();

            int pageCount = (pages as PositionedPageList)?.PageCount ?? 0;

            PdfMetrics.OperationCounter.Add(
                1, new TagList { { PdfTelemetryNames.TenantIdTag, tenantId }, { "pdf.status", "ok" } });
            PdfMetrics.PageCountHistogram.Record(
                pageCount, new TagList { { PdfTelemetryNames.TenantIdTag, tenantId } });
            activity?.SetStatus(ActivityStatusCode.Ok);

            // Always-on layout diagnostics (font.missing-glyph) merge with policy violations;
            // opt-in print diagnostics append on top without re-reporting missing glyphs.
            var diagnostics = new List<PolicyViolation>(policy.Violations);
            if (pages is PositionedPageList positionedPages)
                diagnostics.AddRange(positionedPages.Diagnostics);
            if (options.EnablePrintDiagnostics)
                diagnostics.AddRange(UnsupportedCssDiagnostics.Collect(styled, options.UserStyleSheet));

            return new PdfRenderResult(
                pageCount, byteCount, sw.Elapsed, string.Empty, effectivePolicy.Id, PrintDiagnostics.Collect(options, pages, diagnostics));
        }
        catch (OperationCanceledException)
        {
            // SC4 / Pitfall 4: must precede the general catch; propagate unmodified.
            activity?.SetStatus(ActivityStatusCode.Error, "timeout_or_cancelled");
            throw;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            PdfMetrics.OperationCounter.Add(
                1, new TagList { { PdfTelemetryNames.TenantIdTag, tenantId }, { "pdf.status", "error" } });
            _log.LogError(ex, "PDF render failed for template {TemplateId} correlation {CorrelationId}",
                options.TemplateId ?? string.Empty, options.CorrelationId ?? string.Empty);
            throw;
        }
    }

    // Render deadline: the tighter of the host config cap and the effective
    // policy RenderTimeout (per fragment for multi-page renders). A
    // non-positive policy timeout means the policy sets no deadline.
    private TimeSpan EffectiveTimeout(IPdfCssPolicy policy, int fragments)
    {
        int count = Math.Max(1, fragments);
        TimeSpan configCap = TimeSpan.FromMilliseconds(_configs.Limits.MaxRenderDurationMs * count);
        TimeSpan policyCap = policy.Limits?.RenderTimeout ?? TimeSpan.Zero;
        if (policyCap <= TimeSpan.Zero)
            return configCap;
        policyCap = TimeSpan.FromTicks(policyCap.Ticks * count);
        return policyCap < configCap ? policyCap : configCap;
    }

    private static Encoding ResolveEncoding(PdfRenderOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.DefaultEncoding))
            return Encoding.UTF8;
        try
        {
            return Encoding.GetEncoding(options.DefaultEncoding.Trim());
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException(
                $"Unknown DefaultEncoding '{options.DefaultEncoding}'.", nameof(options), ex);
        }
    }

    // Phase 13/14: build the full-HTML running header/footer spec. Header/footer columns come from
    // options.Header/Footer (programmatic API) OR, when a band is left null by the API, from the CSS
    // @page margin boxes (@top-*/@bottom-*). Precedence is API-wins-per-band (Phase 14 locked
    // decision): a non-null options.Header overrides the entire @top-* band, options.Footer the
    // @bottom-* band. Each non-empty column fragment is wrapped (base font + forced text-align),
    // parsed, and cascaded into a styled fragment document. LayoutEngine lays them out + stamps per
    // page; counter(page)/counter(pages) substitution happens during pagination.
    private async Task<RunningContentSpec?> BuildRunningContentAsync(
        PdfRenderOptions options, IPageRule? pageRule, CancellationToken ct)
    {
        PdfHeaderFooter? header = options.Header;
        PdfHeaderFooter? footer = options.Footer;

        foreach (var band in new[] { header, footer })
        {
            if (band?.FullWidthHtml is not null &&
                (band.LeftHtml is not null || band.CenterHtml is not null || band.RightHtml is not null))
                throw new PdfFormatException("BAND-COLUMNS", "Full-width content cannot be combined with individual columns.");
        }

        // API wins per band: CSS margin boxes only fill a band the API left null.
        bool topFromCss = header is null && (pageRule?.HasTopMarginBoxes ?? false);
        bool bottomFromCss = footer is null && (pageRule?.HasBottomMarginBoxes ?? false);

        bool hasHeader = header is not null || topFromCss;
        bool hasFooter = footer is not null || bottomFromCss;
        if (!hasHeader && !hasFooter) return null;

        async Task<IStyledDocument?> ColumnAsync(string? fragment, string align)
        {
            if (string.IsNullOrWhiteSpace(fragment)) return null;
            string wrapper =
                "<html><head><style>" +
                "html,body{margin:0;padding:0;}" +
                "html,body,p,div,span,td,th{font-family:\"Times New Roman\";font-size:11px;}" +
                ".hf{text-align:" + align + ";}" +
                "</style></head><body><div class=\"hf\">" + fragment + "</div></body></html>";

            IParsedDocument parsed = await _htmlParser.ParseAsync(wrapper, ct).ConfigureAwait(false);
            return await _cascadeEngine.CascadeAsync(parsed, null, ct).ConfigureAwait(false);
        }

        string? headerLeft = header?.FullWidthHtml ?? header?.LeftHtml ?? (topFromCss ? pageRule?.TopLeftHtml : null);
        string? headerCenter = header?.CenterHtml ?? (topFromCss ? pageRule?.TopCenterHtml : null);
        string? headerRight = header?.RightHtml ?? (topFromCss ? pageRule?.TopRightHtml : null);
        string? footerLeft = footer?.FullWidthHtml ?? footer?.LeftHtml ?? (bottomFromCss ? pageRule?.BottomLeftHtml : null);
        string? footerCenter = footer?.CenterHtml ?? (bottomFromCss ? pageRule?.BottomCenterHtml : null);
        string? footerRight = footer?.RightHtml ?? (bottomFromCss ? pageRule?.BottomRightHtml : null);

        return new RunningContentSpec
        {
            HeaderFullWidth = header?.FullWidthHtml is not null,
            FooterFullWidth = footer?.FullWidthHtml is not null,
            HeaderLeft = hasHeader ? await ColumnAsync(headerLeft, "left").ConfigureAwait(false) : null,
            HeaderCenter = hasHeader ? await ColumnAsync(headerCenter, "center").ConfigureAwait(false) : null,
            HeaderRight = hasHeader ? await ColumnAsync(headerRight, "right").ConfigureAwait(false) : null,
            FooterLeft = hasFooter ? await ColumnAsync(footerLeft, "left").ConfigureAwait(false) : null,
            FooterCenter = hasFooter ? await ColumnAsync(footerCenter, "center").ConfigureAwait(false) : null,
            FooterRight = hasFooter ? await ColumnAsync(footerRight, "right").ConfigureAwait(false) : null,
            // Margin-box bands have no explicit HeightMm — the layout falls back to measured height.
            HeaderHeightPt = (float)((header?.HeightMm ?? 0d) * Units.MmToPt),
            FooterHeightPt = (float)((footer?.HeightMm ?? 0d) * Units.MmToPt),
            HeaderSpacingPt = SpacingPt(header),
            FooterSpacingPt = SpacingPt(footer),
            HeaderShowLine = header?.ShowLine ?? false,
            FooterShowLine = footer?.ShowLine ?? false,
            LineColor = "#888888",
        };
    }

    private static float? SpacingPt(PdfHeaderFooter? band)
    {
        if (band?.SpacingMm is not double mm) return null;
        if (!double.IsFinite(mm) || mm < 0d)
            throw new PdfFormatException("OPT-HEADER-SPACING",
                $"PdfHeaderFooter.SpacingMm must be a finite value >= 0; got {mm.ToString(CultureInfo.InvariantCulture)}.");
        return (float)(mm * Units.MmToPt);
    }

    // Glyphs needed by AcroForm appearance streams (default values + drop-down
    // options), threaded into font subsetting so Vietnamese defaults render with
    // an embedded font instead of the Helvetica/WinAnsi fallback.
    // Per-call provider first (it is the most specific), then DI providers in order.
    private IReadOnlyList<IFontFallbackProvider>? FallbackProvidersFor(PdfRenderOptions options)
    {
        if (options.FontFallbackProvider is null)
            return _fontFallbackProviders.Count > 0 ? _fontFallbackProviders : null;
        var merged = new List<IFontFallbackProvider>(_fontFallbackProviders.Count + 1)
        {
            options.FontFallbackProvider
        };
        merged.AddRange(_fontFallbackProviders);
        return merged;
    }

    private static IReadOnlySet<int>? FormFieldCodepoints(PdfRenderOptions options)
    {
        if (options.FormFields is not { Count: > 0 } fields) return null;
        var codepoints = new HashSet<int>();
        foreach (PdfFormField field in fields)
        {
            if (field.DefaultValue is { } value)
                foreach (int cp in FontTextShaping.Codepoints(value)) codepoints.Add(cp);
            foreach (string option in field.Options)
                foreach (int cp in FontTextShaping.Codepoints(option)) codepoints.Add(cp);
        }
        return codepoints.Count > 0 ? codepoints : null;
    }

    public async Task<(byte[] Bytes, PdfRenderResult Metadata)> RenderToBytesAsync(
        string html,
        PdfRenderOptions options,
        CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream();
        PdfRenderResult meta = await RenderAsync(html, ms, options, cancellationToken).ConfigureAwait(false);
        // The built-in buffered writer copies once into this private stream.
        // Transfer its exact-size array. Never expose spare capacity or alias a
        // buffer that an application-provided writer could retain.
        byte[] bytes = _writer is OwnedPdfWriter && ms.Length == ms.Capacity
            ? ms.GetBuffer()
            : ms.ToArray();
        return (bytes, meta);
    }

    public async Task<PdfRenderResult> RenderMultiPageAsync(
        IReadOnlyList<string> htmlPages,
        Stream destination,
        PdfRenderOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(htmlPages);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(options);

        IPdfCssPolicy effectivePolicy = options.Policy ?? _cssPolicy;
        if (htmlPages.Count == 0)
        {
            return new PdfRenderResult(
                0, 0, TimeSpan.Zero, string.Empty, effectivePolicy.Id, Array.Empty<PolicyViolation>());
        }

        // Layout-level merge: collect each fragment's PositionedPageList, concatenate into a
        // single combined list, and write one PDF. This avoids any third-party PDF parsing and
        // works with OwnedPdfWriter's pure-managed structure.
        var allPages = new PositionedPageList();
        var allFonts = new Dictionary<string, EmbeddedFontInfo>(StringComparer.Ordinal);
        var allImages = new Dictionary<string, DecodedImage>(StringComparer.Ordinal);
        var diagnostics = new List<PolicyViolation>();
        int globalPageIndex = 0;
        TimeSpan totalElapsed = TimeSpan.Zero;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(EffectiveTimeout(effectivePolicy, htmlPages.Count));

        var sw = Stopwatch.StartNew();

        // Phase A: parse + cascade (with options.UserStyleSheet, same as RenderAsync) + policy, and
        // build each fragment's running header/footer (API bands win; otherwise its @page margin boxes).
        var prepared = new List<(IStyledDocument Styled, RunningContentSpec? Running)>(htmlPages.Count);
        foreach (string fragmentHtml in htmlPages)
        {
            int htmlBytes = ResolveEncoding(options).GetByteCount(fragmentHtml);
            if (htmlBytes > _configs.Limits.MaxHtmlBytes)
                throw new PdfInputLimitException("HTML-MAX-BYTES", "MaxHtmlBytes", htmlBytes, _configs.Limits.MaxHtmlBytes);

            IParsedDocument parsed = await _htmlParser.ParseAsync(fragmentHtml, cts.Token).ConfigureAwait(false);
            IStyledDocument styled = await _cascadeEngine.CascadeAsync(parsed, options.UserStyleSheet, cts.Token).ConfigureAwait(false);

            if (styled is not IPdfDocumentContext documentContext)
                throw new InvalidOperationException("Styled document must implement IPdfDocumentContext for policy validation.");

            PolicyValidationResult policy = await effectivePolicy.ValidateAsync(documentContext, cts.Token).ConfigureAwait(false);
            if (!policy.Accepted)
                throw new PdfPolicyException(policy.Violations);

            if (policy.Violations.Count > 0)
                diagnostics.AddRange(policy.Violations);
            if (options.EnablePrintDiagnostics)
                diagnostics.AddRange(UnsupportedCssDiagnostics.Collect(styled, options.UserStyleSheet));

            RunningContentSpec? running = await BuildRunningContentAsync(options, styled.PageRule, cts.Token).ConfigureAwait(false);
            prepared.Add((styled, running));
        }

        // Phase B: layout. Two document-wide concerns need a second pass over the fragments:
        //  * counter(page)/counter(pages) number the MERGED document (global offset + total);
        //  * fonts are subset per fragment but the merge keeps ONE subset per family, so every
        //    fragment must subset against the union of all fragments' codepoints — otherwise
        //    glyphs used only in a later fragment are written as GID 0000 (.notdef).
        IReadOnlySet<int>? formFieldCodepoints = FormFieldCodepoints(options);
        var layouts = new IPositionedPageList[prepared.Count];
        // Each document shrinks on its own, like a wkhtmltopdf object; later passes reuse its zoom.
        var fitted = new PdfRenderOptions[prepared.Count];
        long pageCount = 0;
        for (int i = 0; i < prepared.Count; i++)
        {
            var (styledFragment, runningFragment) = prepared[i];
            (layouts[i], fitted[i]) = await LayoutToFitAsync(options, candidate => LayoutFragmentAsync(
                styledFragment, runningFragment, candidate, 0, null, formFieldCodepoints, cts.Token)).ConfigureAwait(false);
            pageCount += PageCountOf(layouts[i]);
            LayoutEngine.CheckPageLimit(pageCount, _configs.Limits);
        }

        if (prepared.Count > 1)
        {
            bool usesCounters = UsesPageCounters(htmlPages, options);
            HashSet<int> union = UnionCodepoints(layouts);
            if (usesCounters)
            {
                // Global page numbers can contain digits no fragment-local number produced.
                for (int digit = '0'; digit <= '9'; digit++) union.Add(digit);
            }

            if (usesCounters || !AllFragmentsCover(layouts))
            {
                if (formFieldCodepoints is not null) union.UnionWith(formFieldCodepoints);
                int? globalTotal = usesCounters ? (int)pageCount : null;
                int offset = 0;
                for (int i = 0; i < prepared.Count; i++)
                {
                    layouts[i] = await LayoutFragmentAsync(
                        prepared[i].Styled, prepared[i].Running, fitted[i],
                        usesCounters ? offset : 0, globalTotal, union, cts.Token).ConfigureAwait(false);
                    StampZoom(layouts[i], fitted[i], options);
                    long nextOffset = (long)offset + PageCountOf(layouts[i]);
                    LayoutEngine.CheckPageLimit(nextOffset, _configs.Limits);
                    offset = (int)nextOffset;
                }
            }
        }

        // Phase C: layout-level merge into one page list.
        var fragmentMissingGlyphs = new List<IReadOnlyList<MissingGlyph>>();
        foreach (IPositionedPageList fragmentPages in layouts)
        {
            if (fragmentPages is PositionedPageList pageList)
            {
                foreach (PositionedPage page in pageList.Pages)
                {
                    var reindexed = new PositionedPage { PageIndex = globalPageIndex++, Zoom = page.Zoom };
                    reindexed.Elements.AddRange(page.Elements.Select(e => new PositionedElement
                    {
                        Source = e.Source,
                        RenderedText = e.RenderedText,
                        FontFamily = e.FontFamily,
                        Bold = e.Bold,
                        Italic = e.Italic,
                        Position = e.Position,
                        PageIndex = reindexed.PageIndex
                    }));
                    allPages.Pages.Add(reindexed);
                }

                foreach (EmbeddedFontInfo fi in pageList.EmbeddedFonts)
                {
                    if (!allFonts.ContainsKey(fi.Family))
                        allFonts[fi.Family] = fi;
                }

                foreach (KeyValuePair<string, DecodedImage> kv in pageList.Images)
                {
                    allImages.TryAdd(kv.Key, kv.Value);
                }

                fragmentMissingGlyphs.Add(pageList.MissingGlyphs);
            }
        }

        allPages.EmbeddedFonts = allFonts.Values.ToList();
        allPages.Images = allImages;
        // Deduped union across fragments (counts summed), capped like a single render.
        allPages.MissingGlyphs = MissingGlyphDiagnostics.Merge(fragmentMissingGlyphs);
        allPages.Diagnostics = MissingGlyphDiagnostics.ToViolations(allPages.MissingGlyphs);
        diagnostics.AddRange(allPages.Diagnostics);

        using Activity? activity = PdfMetrics.Source.StartActivity("pdf.render.multi", ActivityKind.Internal);
        string tenantId = _tenantResolver.GetTenantId() ?? "unknown";
        activity?.SetTag(PdfTelemetryNames.TemplateIdTag, options.TemplateId ?? string.Empty);
        activity?.SetTag(PdfTelemetryNames.TenantIdTag, tenantId);
        if (!string.IsNullOrWhiteSpace(options.CorrelationId))
            activity?.SetTag("pdf.correlation_id", options.CorrelationId);

        PdfRenderOptions effectiveOptions = FormFieldAnchorResolver.Resolve(options, allPages);
        long byteCount = await _writer.WriteAsync(allPages, effectiveOptions, destination, cts.Token).ConfigureAwait(false);
        sw.Stop();
        totalElapsed = sw.Elapsed;

        PdfMetrics.OperationCounter.Add(
            1, new TagList { { PdfTelemetryNames.TenantIdTag, tenantId }, { "pdf.status", "ok" } });
        PdfMetrics.PageCountHistogram.Record(
            allPages.PageCount, new TagList { { PdfTelemetryNames.TenantIdTag, tenantId } });
        activity?.SetStatus(ActivityStatusCode.Ok);

        return new PdfRenderResult(
            allPages.PageCount, byteCount, totalElapsed, string.Empty, effectivePolicy.Id, PrintDiagnostics.Collect(options, allPages, diagnostics));
    }

    // PdfRenderOptions.ShrinkToFit, after wkhtmltopdf EnableIntelligentShrinking: content wider than
    // the printable width is laid out once more on a virtual page as wide as that content (a smaller
    // zoom, never below MinZoom). Like WebKit, there is no further pass: content that grows with the
    // page and still overflows is clipped. Only the width counts; the height still paginates.
    private static async Task<(IPositionedPageList Pages, PdfRenderOptions Options)> LayoutToFitAsync(
        PdfRenderOptions options, Func<PdfRenderOptions, Task<IPositionedPageList>> layout)
    {
        IPositionedPageList pages = await layout(options).ConfigureAwait(false);
        if (!options.ShrinkToFit) return (pages, options);

        float zoom = PageZoom.Of(options);
        float target = MathF.Max(PageZoom.MinOf(options), FittingZoom(pages, options, zoom));
        if (target >= zoom - 1e-4f) return (pages, options);

        PdfRenderOptions fitted = options with { Zoom = target };
        pages = await layout(fitted).ConfigureAwait(false);
        StampZoom(pages, fitted, options);
        return (pages, fitted);
    }

    // The zoom at which the right-most content reaches the right margin; zoom itself when it fits.
    private static float FittingZoom(IPositionedPageList pages, PdfRenderOptions options, float zoom)
    {
        if (pages is not PositionedPageList list) return zoom;
        (float pageWidthPt, _) = LayoutEngine.GetPageDimensions(options);
        float leftPt = (float)(options.Margins.LeftMm * Units.MmToPt);
        float printablePt = pageWidthPt - leftPt - (float)(options.Margins.RightMm * Units.MmToPt);
        float right = 0f;
        foreach (PositionedPage page in list.Pages)
        foreach (PositionedElement element in page.Elements)
        {
            if (element.Source?.TransformGroup is null && element.Position.Right > right)
                right = element.Position.Right;
        }
        // Layout coordinates are virtual (physical / zoom) and the content starts at the left margin.
        float neededPt = right - leftPt / zoom;
        return neededPt * zoom > printablePt + 0.5f ? printablePt / neededPt : zoom;
    }

    private static void StampZoom(IPositionedPageList pages, PdfRenderOptions fitted, PdfRenderOptions requested)
    {
        if (MathF.Abs(fitted.Zoom - requested.Zoom) < 1e-6f || pages is not PositionedPageList list) return;
        foreach (PositionedPage page in list.Pages)
            page.Zoom = fitted.Zoom;
    }

    private Task<IPositionedPageList> LayoutFragmentAsync(
        IStyledDocument styled,
        RunningContentSpec? running,
        PdfRenderOptions options,
        int pageNumberOffset,
        int? totalPagesOverride,
        IReadOnlySet<int>? additionalCodepoints,
        CancellationToken ct) =>
        new LayoutEngine().LayoutAsync(
            styled, options, _configs.Limits, _configs.Policy.AllowModernLayout,
            options.FontResolver ?? _fontResolver, options.ResourceResolver ?? _resourceResolver, _imageDecoder, ct, running,
            additionalCodepoints, pageNumberOffset, totalPagesOverride, FallbackProvidersFor(options));

    private static HashSet<int> UnionCodepoints(IEnumerable<IPositionedPageList> layouts)
    {
        var union = new HashSet<int>();
        foreach (IPositionedPageList layout in layouts)
        {
            if (layout is not PositionedPageList list) continue;
            foreach (EmbeddedFontInfo fi in list.EmbeddedFonts)
                union.UnionWith(fi.UsedCodepoints);
        }
        return union;
    }

    // True when every embedded font subset of every fragment already contains all codepoints used
    // by that family anywhere in the document (no second layout pass needed for fonts).
    private static bool AllFragmentsCover(IEnumerable<IPositionedPageList> layouts)
    {
        var perFamily = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var lists = layouts.OfType<PositionedPageList>().ToList();
        foreach (EmbeddedFontInfo fi in lists.SelectMany(l => l.EmbeddedFonts))
        {
            if (!perFamily.TryGetValue(fi.Family, out HashSet<int>? set))
                perFamily[fi.Family] = set = new HashSet<int>();
            set.UnionWith(fi.UsedCodepoints);
        }

        return lists.SelectMany(l => l.EmbeddedFonts)
            .All(fi => fi.UsedCodepoints.IsSupersetOf(perFamily[fi.Family]));
    }

    private static int PageCountOf(IPositionedPageList pages) =>
        (pages as PositionedPageList)?.PageCount ?? 0;

    // True when any API header/footer column or any fragment (body text or @page margin box)
    // references counter(page)/counter(pages).
    private static bool UsesPageCounters(IReadOnlyList<string> htmlPages, PdfRenderOptions options)
    {
        static bool Has(string? s) => s is not null && s.Contains("counter(", StringComparison.Ordinal);
        static bool BandHas(PdfHeaderFooter? hf) =>
            hf is not null && (Has(hf.FullWidthHtml) || Has(hf.LeftHtml) || Has(hf.CenterHtml) || Has(hf.RightHtml));

        return BandHas(options.Header) || BandHas(options.Footer) || htmlPages.Any(Has);
    }
}
