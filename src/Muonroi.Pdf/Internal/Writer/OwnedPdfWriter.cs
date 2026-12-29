// Phase 8.5 "Owned PDF Writer" — production implementation
//
// Security invariants (SEC-02):
// This writer NEVER emits /JavaScript, /Launch, or /OpenAction entries, and emits
// /EmbeddedFile entries only for caller-supplied PdfRenderOptions.Attachments /
// FacturX XML (PdfEmbeddedFilesBuilder), never from document content.
// The absence of such calls IS the enforcement.
//
// Determinism (DET-01/02/03):
// Fixed sentinel timestamp, fixed subset-prefix, fixed /ID — identical to PdfSharpCoreWriter.

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Pure-managed PDF 1.7 writer. Zero PdfSharpCore types. Emits CID Type0 composite fonts
/// (Identity-H encoding, 2-byte GID content streams) for correct Unicode/Vietnamese rendering.
/// Fonts are embedded via the existing in-house <see cref="TrueTypeFontSubsetter"/>; images
/// are embedded as DCTDecode (JPEG) or FlateDecode raw-RGB (PNG) XObjects.
/// All content and font streams are FlateDecode-compressed via ZLibStream (RFC 1950).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
internal sealed class OwnedPdfWriter : IPdfWriter
{
    // ── determinism sentinels (DET-01/02/03) ─────────────────────────────────

    private const string FixedTrailerId =
        "/ID [<00000000000000000000000000000000><00000000000000000000000000000000>]";

    private const string SentinelDateString = "D:20000101000000Z";

    // ─────────────────────────────────────────────────────────────────────────

    public async ValueTask<long> WriteAsync(
        IPositionedPageList pages,
        PdfRenderOptions options,
        Stream destination,
        CancellationToken ct = default)
    {
        if (pages is not PositionedPageList pageList)
            throw new InvalidOperationException(
                "OwnedPdfWriter requires PositionedPageList from the Muonroi.Pdf engine");

        if (options.WriterMode == PdfWriterMode.Streaming && options.Signature is null)
        {
            return WritePdfInternal(pageList, options, destination, ct);
        }

        if (options.Signature is { } sigForTime && sigForTime.SigningTimeUtc is null)
            options = options with { Signature = sigForTime with { SigningTimeUtc = DateTimeOffset.UtcNow } };

        if (options.Signature is { } signature)
        {
            // Resolve the chain before rendering so the /Contents placeholder
            // can be auto-sized from the exact CMS estimate instead of the
            // legacy fixed 16 KiB. An explicit placeholder is honored exactly;
            // auto-sizing grows and re-renders if a timestamp token or external
            // signature overflows the estimate.
            (List<byte[]> chainDer, PdfLtvValidationData? ltv) =
                await PdfSigner.ResolveChainAndLtvAsync(signature, ct).ConfigureAwait(false);
            bool autoSize = signature.ContentsPlaceholderBytes is null;
            int placeholder = PdfDigitalSigner.PlaceholderBytes(
                signature, chainDer, signature.SigningTimeUtc ?? DateTimeOffset.UtcNow);
            for (int attempt = 0; ; attempt++)
            {
                PdfSignatureOptions attemptSignature =
                    signature with { ContentsPlaceholderBytes = placeholder };
                PdfRenderOptions attemptOptions = options with { Signature = attemptSignature };
                using var signedBuffer = new MemoryStream(16 * 1024);
                WritePdfInternal(pageList, attemptOptions, signedBuffer, ct);
                try
                {
                    (byte[] signed, byte[] cmsDer) = await PdfDigitalSigner.SignInPlaceWithCmsAsync(
                        signedBuffer.ToArray(), attemptSignature, chainDer, ct)
                        .ConfigureAwait(false);
                    if (ltv is not null && PdfDssBuilder.HasValidationData(ltv))
                        signed = PdfSigner.AppendDocumentSecurityStore(signed, ltv, cmsDer);
                    await destination.WriteAsync(signed, 0, signed.Length, ct).ConfigureAwait(false);
                    return signed.Length;
                }
                catch (PdfCmsOverflowException overflow)
                {
                    if (!autoSize || attempt >= 2)
                        throw overflow.ToPublic();
                    placeholder = Math.Min(1024 * 1024,
                        overflow.CmsLength + PdfDigitalSigner.PlaceholderMarginBytes);
                }
            }
        }

        using var buffer = new MemoryStream(16 * 1024);
        WritePdfInternal(pageList, options, buffer, ct);

        int length = checked((int)buffer.Length);
        await destination.WriteAsync(buffer.GetBuffer(), 0, length, ct).ConfigureAwait(false);
        return length;
    }

    private static readonly byte[] FixedFileIdBytes = new byte[16]; // 16 zero bytes matching FixedTrailerId

    private static long WritePdfInternal(
        PositionedPageList pageList,
        PdfRenderOptions options,
        Stream destination,
        CancellationToken ct)
    {
        // Resolve the three orthogonal conformance axes (PDF/A, PDF/UA, PDF/X)
        // and reject combinations the underlying ISO profiles cannot express.
        PdfAConformance conformance = options.Conformance;
        if (conformance is not (PdfAConformance.None or PdfAConformance.PdfA2b
                or PdfAConformance.PdfA3b or PdfAConformance.PdfA3u
                or PdfAConformance.PdfA4 or PdfAConformance.PdfA4e or PdfAConformance.PdfA4f))
            throw new PdfFormatException("PDFA-CONFORMANCE-INVALID",
                $"Unknown PDF/A conformance value {(int)conformance}.");
        PdfUaConformance uaConformance = options.UaConformance;
        if (uaConformance is not (PdfUaConformance.None or PdfUaConformance.PdfUa1 or PdfUaConformance.PdfUa2))
            throw new PdfFormatException("PDFUA-CONFORMANCE-INVALID",
                $"Unknown PDF/UA conformance value {(int)uaConformance}.");
        if (uaConformance == PdfUaConformance.None && options.EnableTaggedPdf)
            uaConformance = PdfUaConformance.PdfUa1; // legacy switch, backward compatible
        PdfXConformance xConformance = options.XConformance;
        if (xConformance is not (PdfXConformance.None or PdfXConformance.PdfX4))
            throw new PdfFormatException("PDFX-CONFORMANCE-INVALID",
                $"Unknown PDF/X conformance value {(int)xConformance}.");

        // Factur-X implies PDF/A-3: upgrade None -> PdfA3b, keep PdfA3b/PdfA3u,
        // reject every other level (the Factur-X specification mandates PDF/A-3).
        if (options.FacturX is not null)
        {
            if (conformance == PdfAConformance.None)
                conformance = PdfAConformance.PdfA3b;
            else if (conformance is not (PdfAConformance.PdfA3b or PdfAConformance.PdfA3u))
                throw new PdfFormatException("FACTURX-PDFA-CONFLICT",
                    $"Factur-X requires PDF/A-3 (ISO 19005-3); {conformance} cannot carry the factur-x.xml attachment.");
        }

        bool isPdfA = conformance != PdfAConformance.None;
        bool isPdfA4 = conformance is PdfAConformance.PdfA4 or PdfAConformance.PdfA4e or PdfAConformance.PdfA4f;
        bool isTagged = uaConformance != PdfUaConformance.None;
        bool isUa2 = uaConformance == PdfUaConformance.PdfUa2;
        bool isPdfX = xConformance == PdfXConformance.PdfX4;

        if (isPdfA && options.Encryption is not null)
            throw new PdfFormatException("PDFA-ENCRYPT-CONFLICT",
                $"PDF/A ({conformance}) forbids encryption (ISO 19005-2/-3 §6.1.12, ISO 19005-4 §6.1).");
        if (isPdfX && options.Encryption is not null)
            throw new PdfFormatException("PDFX-ENCRYPT-CONFLICT",
                "PDF/X-4 (ISO 15930-7) forbids encryption / access restrictions.");
        if (isPdfX && (isPdfA || isUa2))
            throw new PdfFormatException("PDFX-CONFORMANCE-CONFLICT",
                "PDF/X-4 is a PDF 1.6 profile (ISO 15930-7) and cannot be combined with PDF/A or PDF/UA-2 in this writer; render separate files per profile.");
        if (isPdfX && options.Attachments is { Count: > 0 })
            throw new PdfFormatException("PDFX-ATTACHMENT-CONFLICT",
                "PDF/X-4 (ISO 15930-7) does not permit embedded files; use PdfA4f for associated files.");
        if (isPdfX && options.Signature is not null)
            throw new PdfFormatException("PDFX-SIGNATURE-CONFLICT",
                "PDF/X-4 (ISO 15930-7) print-exchange files must not carry signature fields in this writer.");
        if (isPdfX && options.FormFields is { Count: > 0 })
            throw new PdfFormatException("PDFX-FORM-CONFLICT",
                "PDF/X-4 (ISO 15930-7) print-exchange files must not carry interactive form fields in this writer.");
        if (isPdfX && string.IsNullOrWhiteSpace(options.Metadata?.Title))
            throw new PdfFormatException("PDFX-TITLE-MISSING",
                "PDF/X-4 (ISO 15930-7) requires a document title in XMP metadata; set PdfRenderOptions.Metadata.Title.");
        if (isUa2 && conformance is PdfAConformance.PdfA2b or PdfAConformance.PdfA3b or PdfAConformance.PdfA3u)
            throw new PdfFormatException("PDFUA2-PDFA-CONFLICT",
                $"PDF/UA-2 (ISO 14289-2) is PDF 2.0 based and cannot be combined with {conformance} (PDF 1.7 based); use PdfA4/PdfA4e/PdfA4f for a combined archival + accessible file.");
        if (isUa2 && string.IsNullOrWhiteSpace(options.Metadata?.Language))
            throw new PdfFormatException("PDFUA2-LANG-MISSING",
                "PDF/UA-2 (ISO 14289-2 §8.2.3) requires the document language; set PdfRenderOptions.Metadata.Language (e.g. \"vi-VN\"). No language is fabricated.");
        if (isUa2 && string.IsNullOrWhiteSpace(options.Metadata?.Title))
            throw new PdfFormatException("PDFUA2-TITLE-MISSING",
                "PDF/UA-2 (ISO 14289-2 §8.2.2) requires a document title (XMP dc:title); set PdfRenderOptions.Metadata.Title. No title is fabricated.");

        if (conformance == PdfAConformance.PdfA2b && options.Attachments is { Count: > 0 })
            throw new PdfFormatException("PDFA-ATTACHMENT-CONFLICT",
                "PDF/A-2b only permits embedded files that are themselves PDF/A-2 conformant (ISO 19005-2 §6.8); use PdfA3b/PdfA3u or PdfA4f for arbitrary attachments.");
        if (conformance is PdfAConformance.PdfA4 or PdfAConformance.PdfA4e
            && options.Attachments is { Count: > 0 } a4Attachments)
        {
            foreach (PdfAttachment attachment in a4Attachments)
            {
                if (attachment?.Data is null || !IsPdfA4Document(attachment.Data))
                    throw new PdfFormatException("PDFA-ATTACHMENT-CONFLICT",
                        $"PDF/A-4{(conformance == PdfAConformance.PdfA4e ? "e" : string.Empty)} only permits embedded files that are themselves PDF/A-4 conforming (ISO 19005-4 §6.7); attachment '{attachment?.FileName}' is not. Use PdfA4f for arbitrary embedded files.");
            }
        }

        // Encryption key material must never be deterministic: a fresh random
        // file ID per document (determinism sentinels apply only to plaintext
        // output). Encrypted output also forces Buffered mode — object streams
        // must be encrypted whole (ISO 32000-1 §7.5.7), which the compressed
        // store does not do, so CompressedObjectStreams/Streaming would corrupt.
        byte[] fileId = options.Encryption is not null
            ? RandomNumberGenerator.GetBytes(16)
            : FixedFileIdBytes;
        string trailerId = options.Encryption is not null
            ? $"/ID [<{Convert.ToHexString(fileId)}><{Convert.ToHexString(fileId)}>]"
            : FixedTrailerId;

        IPdfStreamEncryptor? encryptor = options.Encryption is not null
            ? options.Encryption.Algorithm == PdfEncryptionAlgorithm.Aes256
                ? new PdfAes256Encryptor(options.Encryption, fileId)
                : new PdfEncryptor(options.Encryption, fileId)
            : null;

        // ISO 19005-4 / ISO 14289-2 are PDF 2.0 profiles; ISO 15930-7 (PDF/X-4) is PDF 1.6.
        string pdfVersion = encryptor?.RequiredPdfHeader
            ?? (isPdfA4 || isUa2 ? "2.0" : isPdfX ? "1.6" : "1.7");
        PdfWriterMode effectiveMode = options.Signature is not null || encryptor is not null
            ? PdfWriterMode.Buffered
            : options.WriterMode;

        (float pageWidthPt, float pageHeightPt) = GetPageDimensions(options);
        // PdfRenderOptions.Zoom: layout coordinates live on a virtual page of (physical / zoom);
        // the content stream is scaled back by zoom. MediaBox, author-positioned form fields and
        // signature rects stay in physical space. ShrinkToFit can give a page its own zoom.
        _ = PageZoom.Of(options); // validate up front

        var store = new StreamingPdfObjectStore(
            mode: effectiveMode,
            streamingTarget: effectiveMode == PdfWriterMode.Streaming ? destination : null,
            pdfVersion: pdfVersion,
            trailerId: trailerId);

        int catalogId = store.ReserveId();   // 1
        int pagesRootId = store.ReserveId(); // 2

        int pageCount = pageList.Pages.Count;
        int[] pageObjIds = new int[pageCount];
        int[] contentObjIds = new int[pageCount];
        for (int i = 0; i < pageCount; i++)
        {
            pageObjIds[i] = store.ReserveId();
            contentObjIds[i] = store.ReserveId();
        }

        // Reserve CID font object IDs: Type0, CIDFont, FontDescriptor, FontFile2, ToUnicode = 5 per font
        // Use List for stable insertion-order (DET-01/02).
        var embeddedByFamily = new Dictionary<string, EmbeddedFontInfo>(StringComparer.Ordinal);
        var faceByFamily = new Dictionary<string, TrueTypeFontFace?>(StringComparer.Ordinal);
        foreach (EmbeddedFontInfo fi in pageList.EmbeddedFonts)
        {
            if (embeddedByFamily.TryAdd(fi.Family, fi))
                faceByFamily[fi.Family] = fi.SourceBytes.IsEmpty
                    ? null
                    : TrueTypeFontFace.TryParse(fi.SourceBytes);
        }

        var fontResources = new List<(string ResourceName, FontObjectIds Ids, EmbeddedFontInfo Info)>();
        {
            int idx = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (EmbeddedFontInfo fi in pageList.EmbeddedFonts)
            {
                if (!seen.Add(fi.Family)) continue;
                // CBDT color-bitmap families render as image XObjects, not CID fonts.
                if (fi.IsColorBitmapFont) continue;
                var ids = new FontObjectIds(
                    Type0Id: store.ReserveId(),
                    CIDFontId: store.ReserveId(),
                    DescriptorId: store.ReserveId(),
                    FontFileId: store.ReserveId(),
                    ToUnicodeId: store.ReserveId());
                fontResources.Add(($"F{idx}", ids, fi));
                idx++;
            }
        }

        // Reserve image XObject IDs: List for stable ordering.
        var imageResources = new List<(string ResourceName, int ObjectId, string Src)>();
        {
            int idx = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, DecodedImage> kv in pageList.Images)
            {
                if (!seen.Add(kv.Key)) continue;
                imageResources.Add(($"Im{idx}", store.ReserveId(), kv.Key));
                idx++;
            }
        }

        // Color emoji glyph images (CBDT PNGs), one XObject per used glyph.
        var colorImageResources =
            new List<(string ResourceName, int ObjectId, DecodedImage Image, string Family)>();
        var colorResByFamilyGid = new Dictionary<(string, ushort), string>();
        {
            int idx = 0;
            foreach (EmbeddedFontInfo fi in pageList.EmbeddedFonts)
            {
                if (fi.ColorGlyphs is null)
                    continue;
                foreach ((ushort gid, ColorGlyphImage glyph) in
                         fi.ColorGlyphs.OrderBy(kvp => kvp.Key))
                {
                    string resName = $"Cg{idx++}";
                    colorImageResources.Add((resName, store.ReserveId(),
                        new DecodedImage(glyph.WidthPx, glyph.HeightPx,
                            glyph.PngBytes, "image/png"), fi.Family));
                    colorResByFamilyGid[(fi.Family, gid)] = resName;
                }
            }
        }

        // Optional XMP Metadata + PDF/A ICC OutputIntent object IDs (reserved ONLY when enabled).
        bool emitXmp = isPdfA || isTagged || isPdfX;
        int xmpId = emitXmp ? store.ReserveId() : -1;
        int iccProfileId = isPdfA || isPdfX ? store.ReserveId() : -1;

        // Optional PAdES / PKCS#7 digital signature object IDs (reserved ONLY when Signature enabled).
        int sigObjId = options.Signature is not null ? store.ReserveId() : -1;
        int sigWidgetId = options.Signature is not null ? store.ReserveId() : -1;
        int sigAppearanceId = options.Signature?.Appearance is not null ? store.ReserveId() : -1;
        int sigTargetPageIndex = options.Signature?.Appearance is { } sigAp
            ? Math.Clamp(sigAp.PageIndex, 0, Math.Max(0, pageCount - 1))
            : 0;

        // Optional AcroForm fields (text/check box/radio/drop-down). Prepared (validated +
        // ids reserved) before pages are emitted so /Annots can reference the widgets;
        // null when absent, keeping form-less output byte-identical.
        PdfAcroFormBuilder? acroForm = PdfAcroFormBuilder.Prepare(
            options.FormFields, pageCount, store.ReserveId,
            options.Signature is { } sigForName
                ? (string.IsNullOrWhiteSpace(sigForName.FieldName) ? "Signature1" : sigForName.FieldName)
                : null);

        // Optional embedded associated files (Attachments + Factur-X). Prepared (validated +
        // ids reserved) up front; null when absent, keeping attachment-free output byte-identical.
        PdfEmbeddedFilesBuilder? embeddedFiles = PdfEmbeddedFilesBuilder.Prepare(
            options.Attachments, options.FacturX, store.ReserveId);

        PdfStructureTreeBuilder? structTree = isTagged ? new PdfStructureTreeBuilder(pdfUa2: isUa2, groupRuns: true) : null;

        // Build cp→newGid map per family from the authoritative mapping threaded out of the subsetter.
        var cpToNewGidMap = new Dictionary<string, Dictionary<int, ushort>>(StringComparer.Ordinal);
        foreach ((_, _, EmbeddedFontInfo fi) in fontResources)
        {
            if (!cpToNewGidMap.ContainsKey(fi.Family))
                cpToNewGidMap[fi.Family] = new Dictionary<int, ushort>(fi.CpToNewGid);
        }

        // ── Emit objects ────────────────────────────────────────────────────

        // Object 2: Pages root
        store.WriteObject(pagesRootId, w =>
        {
            w.WriteRaw("<< /Type /Pages /Kids [");
            for (int i = 0; i < pageCount; i++)
                w.WriteRaw($" {pageObjIds[i]} 0 R");
            w.WriteRawLine($" ] /Count {pageCount} >>");
        });

        // Build family → resourceName map for fast lookup
        var familyToResName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string rn, _, EmbeddedFontInfo fi) in fontResources)
            familyToResName[fi.Family] = rn;

        // Build src → resourceName map for images
        var srcToResName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string rn, _, string src) in imageResources)
            srcToResName[src] = rn;

        // Reuse scratch storage within one document. Drop oversized buffers before
        // starting another page so a single dense page cannot pin its capacity.
        var content = new StringBuilder(4096);
        using var compressed = new MemoryStream(4096);

        // Per-page objects
        for (int i = 0; i < pageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            PositionedPage page = pageList.Pages[i];
            float zoom = PageZoom.Of(options, page);
            float layoutHeightPt = pageHeightPt / zoom;

            // Determine which fonts and images appear on this page
            var pageFonts = new List<(string ResourceName, FontObjectIds Ids)>();
            foreach (var (rn, ids, fi) in fontResources)
            {
                if (page.Elements.Any(e => e.Source is InlineBox ib && e.ResolvedFontFamily(ib) == fi.Family))
                    pageFonts.Add((rn, ids));
            }

            var pageImages = new List<(string ResourceName, int ObjectId)>();
            foreach (var (rn, oid, src) in imageResources)
            {
                if (page.Elements.Any(e =>
                        (e.Source is ReplacedBox rb && rb.Src == src) ||
                        (e.Source?.BackgroundImageSrc == src)))
                    pageImages.Add((rn, oid));
            }
            foreach (var (rn, oid, _, family) in colorImageResources)
            {
                if (page.Elements.Any(e => e.Source is InlineBox ib &&
                        e.ResolvedFontFamily(ib) == family))
                    pageImages.Add((rn, oid));
            }

            // Phase 14/15: gradient backgrounds → one inline shading per gradient element.
            var gradientResNames = new Dictionary<PositionedElement, string>();
            var radialEllipseCms = new Dictionary<PositionedElement, string>();
            var pageShadings = new List<(string ResName, string Dict)>();
            {
                int gi = 0;
                foreach (PositionedElement el in page.Elements)
                {
                    string? dict = null;
                    if (el.Source?.BackgroundGradient is { Stops.Count: >= 2 } linGrad)
                    {
                        dict = BuildAxialShadingDict(linGrad, el.Position, layoutHeightPt);
                    }
                    else if (el.Source?.BackgroundRadialGradient is { Stops.Count: >= 2 } radGrad)
                    {
                        dict = BuildRadialShadingDict(radGrad, el.Position, layoutHeightPt, out string? ellipseCm);
                        if (ellipseCm is not null)
                            radialEllipseCms[el] = ellipseCm;
                    }
                    if (dict is null) continue;
                    string resName = $"Sh{gi++}";
                    gradientResNames[el] = resName;
                    pageShadings.Add((resName, dict));
                }
            }

            // Collect non-opaque alpha states (/ExtGState /ca /CA) needed on this page.
            var extGStateByKey = new Dictionary<int, string>();
            var pageExtGStates = new List<(string ResName, float Alpha)>();
            string? RegisterAlpha(float alpha)
            {
                if (alpha >= 0.999f) return null;
                float clamped = Math.Clamp(alpha, 0f, 1f);
                int key = (int)MathF.Round(clamped * 1000f);
                if (!extGStateByKey.TryGetValue(key, out string? resName))
                {
                    resName = $"GS{pageExtGStates.Count}";
                    extGStateByKey[key] = resName;
                    pageExtGStates.Add((resName, key / 1000f));
                }
                return resName;
            }
            foreach (PositionedElement el in page.Elements)
            {
                if (el.Source is null) continue;
                float op = el.Source.Opacity;
                if (op < 0.999f) RegisterAlpha(op);
                if (el.Source.BackgroundColor is { Length: > 0 } bgc)
                {
                    var (_, _, _, bgA) = ParseColorWithAlpha(bgc);
                    if (bgA * op < 0.999f) RegisterAlpha(bgA * op);
                }
                if (el.Source is InlineBox ib && ib.Color is { Length: > 0 } ic)
                {
                    var (_, _, _, cA) = ParseColorWithAlpha(ic);
                    if (cA * op < 0.999f) RegisterAlpha(cA * op);
                }
                if (el.Source.BoxShadows is { Count: > 0 } shadows)
                {
                    foreach (BoxShadowLayer sh in shadows)
                    {
                        var (_, _, _, shA) = ParseColorWithAlpha(sh.Color);
                        float baseAlpha = shA * op;
                        int steps = sh.BlurRadiusPt > 0.5f ? 3 : 1;
                        for (int s = 0; s < steps; s++)
                        {
                            float stepAlpha = steps == 1 ? baseAlpha : baseAlpha * (0.45f / steps) * (steps - s);
                            if (stepAlpha < 0.999f) RegisterAlpha(stepAlpha);
                        }
                    }
                }
            }

            // Reserve annotation object IDs for this page's link annotations
            int[] annotIds = page.LinkAnnotations
                .Select(_ => store.ReserveId())
                .ToArray();

            if (content.Capacity > 32 * 1024)
                content = new StringBuilder(4096);
            else
                content.Clear();
            compressed.SetLength(0);
            if (compressed.Capacity > 64 * 1024)
                compressed.Capacity = 4096;

            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                bool scale = !PageZoom.IsIdentity(zoom);
                if (scale)
                {
                    string z = zoom.ToString("F4", CultureInfo.InvariantCulture);
                    zlib.Write(Encoding.ASCII.GetBytes($"q\n{z} 0 0 {z} 0 0 cm\n"));
                }
                BuildContentStream(content, zlib, page, i, layoutHeightPt, familyToResName,
                    srcToResName, cpToNewGidMap, gradientResNames, radialEllipseCms, extGStateByKey, structTree,
                    embeddedByFamily, faceByFamily, colorResByFamilyGid);
                if (scale) zlib.Write("\nQ\n"u8);
            }
            byte[] compressedContent = compressed.ToArray();
            byte[] contentPayload = encryptor is not null
                ? encryptor.EncryptData(compressedContent, contentObjIds[i])
                : compressedContent;

            // Content stream
            store.WriteObject(contentObjIds[i], w =>
            {
                w.WriteRawLine($"<< /Length {contentPayload.Length} /Filter /FlateDecode >>");
                w.WriteRawLine("stream");
                w.WriteBytes(contentPayload);
                w.WriteRawLine("\nendstream");
            }, isStreamObject: true);

            // Page dict
            store.WriteObject(pageObjIds[i], w =>
            {
                w.WriteRaw($"<< /Type /Page /Parent {pagesRootId} 0 R");
                w.WriteRaw($" /MediaBox [0 0 {pageWidthPt.ToString("F2", CultureInfo.InvariantCulture)} {pageHeightPt.ToString("F2", CultureInfo.InvariantCulture)}]");
                if (isPdfX)
                {
                    // ISO 15930-7: every page defines TrimBox (finished size); no bleed
                    // area is generated, so BleedBox coincides with TrimBox/MediaBox.
                    string box = $"[0 0 {pageWidthPt.ToString("F2", CultureInfo.InvariantCulture)} {pageHeightPt.ToString("F2", CultureInfo.InvariantCulture)}]";
                    w.WriteRaw($" /TrimBox {box} /BleedBox {box}");
                }
                w.WriteRaw($" /Contents {contentObjIds[i]} 0 R");
                if (structTree is not null)
                    w.WriteRaw($" /StructParents {structTree.GetStructParentsKey(i)}");
                if (pageFonts.Count > 0 || pageImages.Count > 0 || pageShadings.Count > 0 || pageExtGStates.Count > 0)
                {
                    w.WriteRaw(" /Resources <<");
                    if (pageFonts.Count > 0)
                    {
                        w.WriteRaw(" /Font <<");
                        foreach ((string rn, FontObjectIds ids) in pageFonts)
                            w.WriteRaw($" /{rn} {ids.Type0Id} 0 R");
                        w.WriteRaw(" >>");
                    }
                    if (pageImages.Count > 0)
                    {
                        w.WriteRaw(" /XObject <<");
                        foreach ((string rn, int oid) in pageImages)
                            w.WriteRaw($" /{rn} {oid} 0 R");
                        w.WriteRaw(" >>");
                    }
                    if (pageShadings.Count > 0)
                    {
                        w.WriteRaw(" /Shading <<");
                        foreach ((string rn, string dict) in pageShadings)
                            w.WriteRaw($" /{rn} {dict}");
                        w.WriteRaw(" >>");
                    }
                    if (pageExtGStates.Count > 0)
                    {
                        w.WriteRaw(" /ExtGState <<");
                        foreach ((string rn, float a) in pageExtGStates)
                        {
                            string aStr = a.ToString("F3", CultureInfo.InvariantCulture);
                            w.WriteRaw($" /{rn} << /Type /ExtGState /ca {aStr} /CA {aStr} >>");
                        }
                        w.WriteRaw(" >>");
                    }
                    w.WriteRaw(" >>");
                }
                // /Annots array for link annotations (+ signature/form widgets on their pages)
                bool includeSigWidgetOnPage = i == sigTargetPageIndex && sigWidgetId > 0;
                IReadOnlyList<int> formWidgetIds = acroForm?.WidgetIdsOnPage(i) ?? Array.Empty<int>();
                if (annotIds.Length > 0 || includeSigWidgetOnPage || formWidgetIds.Count > 0)
                {
                    w.WriteRaw(" /Annots [");
                    foreach (int annotId in annotIds)
                        w.WriteRaw($" {annotId} 0 R");
                    if (includeSigWidgetOnPage)
                        w.WriteRaw($" {sigWidgetId} 0 R");
                    foreach (int widgetId in formWidgetIds)
                        w.WriteRaw($" {widgetId} 0 R");
                    w.WriteRaw(" ]");
                }
                w.WriteRawLine(" >>");
            });

            // Emit annotation indirect objects for this page
            for (int j = 0; j < page.LinkAnnotations.Count; j++)
            {
                LinkAnnotation annot = page.LinkAnnotations[j];
                int annotObjId = annotIds[j];

                if (annot.Href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                    continue;

                float llx = annot.X * zoom;
                float lly = (layoutHeightPt - annot.Y - annot.Height) * zoom;
                float urx = (annot.X + annot.Width) * zoom;
                float ury = (layoutHeightPt - annot.Y) * zoom;

                store.WriteObject(annotObjId, w =>
                {
                    w.WriteRaw("<< /Type /Annot");
                    w.WriteRaw(" /Subtype /Link");
                    w.WriteRaw($" /Rect [{llx.ToString("F4", CultureInfo.InvariantCulture)} {lly.ToString("F4", CultureInfo.InvariantCulture)} {urx.ToString("F4", CultureInfo.InvariantCulture)} {ury.ToString("F4", CultureInfo.InvariantCulture)}]");
                    w.WriteRaw(" /Border [0 0 0]");
                    w.WriteRaw($" /A << /S /URI /URI {FormatPdfString(annot.Href, encryptor, annotObjId)} >>");
                    w.WriteRawLine(" >>");
                });
            }
        }

        // CID font objects (one set per embedded font)
        foreach ((string resName, FontObjectIds ids, EmbeddedFontInfo fi) in fontResources)
        {
            EmitCidFontObjects(store, ids, fi, cpToNewGidMap.TryGetValue(fi.Family, out var m) ? m : null, encryptor);
        }

        // Image XObjects
        foreach ((string resName, int objectId, string src) in imageResources)
        {
            if (!pageList.Images.TryGetValue(src, out DecodedImage? image))
                continue;
            EmitImageXObject(store, objectId, image, encryptor);
        }
        foreach ((string _, int objectId, DecodedImage image, string _) in colorImageResources)
            EmitImageXObject(store, objectId, image, encryptor);

        // XMP Metadata (PDF/A and/or PDF/UA and/or PDF/X) + ICC sRGB OutputIntent profile
        if (emitXmp)
        {
            byte[] xmpBytes = PdfAConformanceHelper.BuildXmpMetadata(
                options.Metadata,
                "2000-01-01T00:00:00Z",
                conformance,
                uaConformance,
                xConformance,
                facturX: options.FacturX);
            byte[] xmpPayload = (encryptor is not null && encryptor.EncryptMetadata)
                ? encryptor.EncryptData(xmpBytes, xmpId)
                : xmpBytes;
            store.WriteObject(xmpId, w =>
            {
                w.WriteRawLine($"<< /Type /Metadata /Subtype /XML /Length {xmpPayload.Length} >>");
                w.WriteRawLine("stream");
                w.WriteBytes(xmpPayload);
                w.WriteRawLine("\nendstream");
            }, isStreamObject: true);
        }

        if (isPdfA || isPdfX)
        {
            byte[] iccCompressed = CompressFlateDecode(PdfAConformanceHelper.GetSrgbIccProfile());
            store.WriteObject(iccProfileId, w =>
            {
                w.WriteRawLine($"<< /N 3 /Filter /FlateDecode /Length {iccCompressed.Length} >>");
                w.WriteRawLine("stream");
                w.WriteBytes(iccCompressed);
                w.WriteRawLine("\nendstream");
            }, isStreamObject: true);
        }

        // PDF/UA Structure Tree (/StructTreeRoot + /ParentTree + /StructElem)
        int structTreeRootId = -1;
        if (structTree is not null)
        {
            structTreeRootId = structTree.EmitStructureTree(
                store.ReserveId,
                (objId, dict) => store.WriteObject(objId, w => w.WriteRawLine(dict)),
                pageObjIds,
                (text, objId) => FormatPdfString(text, encryptor, objId));
        }

        // PAdES-B/T/LT or PKCS#7 signature dictionary + widget annotation (+ optional visible /AP stamp + /DSS)
        int dssObjId = -1;
        if (options.Signature is { } sigOpts)
        {
            string fieldName = string.IsNullOrWhiteSpace(sigOpts.FieldName) ? "Signature1" : sigOpts.FieldName;
            string subFilter = sigOpts.UseCadesDetached ? "/ETSI.CAdES.detached" : "/adbe.pkcs7.detached";

            string rectStr = "[0 0 0 0]";
            if (sigOpts.Appearance is { } ap && sigAppearanceId > 0)
            {
                string signerCn = PdfDigitalSigner.ExtractSignerCommonName(sigOpts);
                DateTimeOffset sigTime = sigOpts.SigningTimeUtc ?? DateTimeOffset.UtcNow;
                AppearanceBuildResult built = PdfSignatureAppearanceBuilder.Build(
                    ap, sigOpts, signerCn,
                    sigTime.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture),
                    store.ReserveId);
                foreach (AppearanceExtraObject extra in built.ExtraObjects)
                {
                    if (extra.StreamBytes is null)
                    {
                        store.WriteObject(extra.ObjectId, w => w.WriteRawLine(extra.DictPrefix));
                    }
                    else
                    {
                        byte[] extraPayload = extra.PreEncoded
                            ? extra.StreamBytes
                            : CompressFlateDecode(extra.StreamBytes);
                        if (encryptor is not null)
                            extraPayload = encryptor.EncryptData(extraPayload, extra.ObjectId);
                        string extraDict = extra.PreEncoded
                            ? $"{extra.DictPrefix} /Length {extraPayload.Length} >>"
                            : $"{extra.DictPrefix} /Filter /FlateDecode /Length {extraPayload.Length} >>";
                        store.WriteObject(extra.ObjectId, w =>
                        {
                            w.WriteRawLine(extraDict);
                            w.WriteRawLine("stream");
                            w.WriteBytes(extraPayload);
                            w.WriteRawLine("\nendstream");
                        }, isStreamObject: true);
                    }
                }
                byte[] apCompressed = CompressFlateDecode(built.ContentStream);
                string formDictPrefix = built.FormDictPrefix;
                byte[] apPayload = encryptor is not null
                    ? encryptor.EncryptData(apCompressed, sigAppearanceId)
                    : apCompressed;
                store.WriteObject(sigAppearanceId, w =>
                {
                    w.WriteRawLine($"{formDictPrefix} /Filter /FlateDecode /Length {apPayload.Length} >>");
                    w.WriteRawLine("stream");
                    w.WriteBytes(apPayload);
                    w.WriteRawLine("\nendstream");
                }, isStreamObject: true);

                float llx = ap.X;
                float lly = pageHeightPt - ap.Y - ap.Height;
                float urx = ap.X + ap.Width;
                float ury = pageHeightPt - ap.Y;
                rectStr = $"[{llx.ToString("F4", CultureInfo.InvariantCulture)} {lly.ToString("F4", CultureInfo.InvariantCulture)} {urx.ToString("F4", CultureInfo.InvariantCulture)} {ury.ToString("F4", CultureInfo.InvariantCulture)}]";
            }

            store.WriteObject(sigWidgetId, w =>
            {
                w.WriteRaw("<< /Type /Annot /Subtype /Widget /FT /Sig");
                w.WriteRaw($" /T {FormatPdfString(fieldName, encryptor, sigWidgetId)}");
                w.WriteRaw($" /Rect {rectStr} /F 132");
                if (pageObjIds.Length > 0)
                    w.WriteRaw($" /P {pageObjIds[sigTargetPageIndex]} 0 R");
                if (sigAppearanceId > 0)
                    w.WriteRaw($" /AP << /N {sigAppearanceId} 0 R >>");
                w.WriteRaw($" /V {sigObjId} 0 R");
                string? lockDict = PdfSigner.BuildFieldLockDict(sigOpts);
                if (lockDict is not null)
                    w.WriteRaw($" /Lock {lockDict}");
                w.WriteRawLine(" >>");
            });

            store.WriteObject(sigObjId, w =>
            {
                w.WriteRaw($"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter {subFilter}");
                w.WriteRaw($" /ByteRange {PdfDigitalSigner.ByteRangePlaceholder}");
                w.WriteRaw($" /Contents <{new string('0', PdfDigitalSigner.PlaceholderBytes(sigOpts) * 2)}>");
                DateTimeOffset sigTime2 = sigOpts.SigningTimeUtc ?? DateTimeOffset.UtcNow;
                string sigDate = "D:" + sigTime2.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "Z";
                w.WriteRaw($" /M {FormatPdfString(sigDate, encryptor, sigObjId)}");
                string? reference = PdfSigner.BuildReferenceArray(
                    sigOpts, new Muonroi.Pdf.Manipulation.PdfRef(catalogId, 0));
                if (reference is not null)
                    w.WriteRaw($" /Reference {reference}");
                if (!string.IsNullOrEmpty(sigOpts.Reason))
                    w.WriteRaw($" /Reason {FormatPdfString(sigOpts.Reason, encryptor, sigObjId)}");
                if (!string.IsNullOrEmpty(sigOpts.Location))
                    w.WriteRaw($" /Location {FormatPdfString(sigOpts.Location, encryptor, sigObjId)}");
                if (!string.IsNullOrEmpty(sigOpts.ContactInfo))
                    w.WriteRaw($" /ContactInfo {FormatPdfString(sigOpts.ContactInfo, encryptor, sigObjId)}");
                w.WriteRawLine(" >>");
            });

            if (PdfDssBuilder.HasValidationData(sigOpts.LtvValidationData) && sigOpts.LtvValidationData is { } ltvData)
            {
                DssBuildResult dss = PdfDssBuilder.Build(ltvData, store.ReserveId);
                dssObjId = dss.DssObjectId;
                foreach (DssStreamObject dssStream in dss.StreamObjects)
                {
                    byte[] compressedDer = CompressFlateDecode(dssStream.RawDerBytes);
                    byte[] dssPayload = encryptor is not null
                        ? encryptor.EncryptData(compressedDer, dssStream.ObjectId)
                        : compressedDer;
                    store.WriteObject(dssStream.ObjectId, w =>
                    {
                        w.WriteRawLine($"<< /Filter /FlateDecode /Length {dssPayload.Length} >>");
                        w.WriteRawLine("stream");
                        w.WriteBytes(dssPayload);
                        w.WriteRawLine("\nendstream");
                    }, isStreamObject: true);
                }
                store.WriteObject(dss.DssObjectId, w => w.WriteRawLine(dss.DssDictionary));
            }
        }

        // AcroForm field/widget/appearance objects (ids reserved before page emission).
        acroForm?.Emit(
            store, encryptor, pageHeightPt, pageObjIds,
            fontResources.Select(fr => (fr.ResourceName, fr.Ids.Type0Id, fr.Info.Family)).ToList(),
            cpToNewGidMap,
            (text, objId) => FormatPdfString(text, encryptor, objId));

        // Embedded associated files (Filespec + EmbeddedFile streams + EmbeddedFiles name tree).
        embeddedFiles?.Emit(
            store, encryptor,
            static data => CompressFlateDecode(data),
            (text, objId) => FormatPdfString(text, encryptor, objId),
            SentinelDateString);

        // Object 1: Catalog (emitted after structTree / DSS are known; sorted to ID 1 in Buffered mode)
        store.WriteObject(catalogId, w =>
        {
            w.WriteRaw($"<< /Type /Catalog /Pages {pagesRootId} 0 R");
            if (emitXmp)
            {
                w.WriteRaw($" /Metadata {xmpId} 0 R");
            }
            if (isPdfA)
            {
                w.WriteRaw($" /OutputIntents [ << /Type /OutputIntent /S /GTS_PDFA1 /OutputConditionIdentifier (sRGB IEC61966-2.1) /RegistryName (http://www.color.org) /Info (sRGB IEC61966-2.1) /DestOutputProfile {iccProfileId} 0 R >> ]");
            }
            else if (isPdfX)
            {
                w.WriteRaw($" /OutputIntents [ << /Type /OutputIntent /S /GTS_PDFX /OutputConditionIdentifier (sRGB IEC61966-2.1) /RegistryName (http://www.color.org) /Info (sRGB IEC61966-2.1) /DestOutputProfile {iccProfileId} 0 R >> ]");
            }
            if (embeddedFiles is not null)
            {
                w.WriteRaw(embeddedFiles.CatalogFragment());
            }
            string? lang = options.Metadata?.Language ?? (isTagged && !isUa2 ? "en-US" : null);
            if (!string.IsNullOrWhiteSpace(lang))
            {
                w.WriteRaw($" /Lang {FormatPdfString(lang, encryptor, catalogId)}");
            }
            if (structTreeRootId > 0)
            {
                // ISO 14289-1 §7.1 and ISO 14289-2 §8.11.2 both require
                // DisplayDocTitle true (veraPDF enforces it for UA-2 as well).
                w.WriteRaw($" /MarkInfo << /Marked true >> /StructTreeRoot {structTreeRootId} 0 R /ViewerPreferences << /DisplayDocTitle true >>");
            }
            if (acroForm is not null)
            {
                w.WriteRaw(acroForm.CatalogFragment(
                    sigWidgetId,
                    (text, objId) => FormatPdfString(text, encryptor, objId), catalogId));
            }
            else if (sigWidgetId > 0)
            {
                w.WriteRaw($" /AcroForm << /Fields [ {sigWidgetId} 0 R ] /SigFlags 3 >>");
            }
            if (dssObjId > 0)
            {
                w.WriteRaw($" /DSS {dssObjId} 0 R");
            }
            if (options.Signature is { CertificationLevel: not PdfCertificationLevel.None })
            {
                w.WriteRaw($" /Perms << /DocMDP {sigObjId} 0 R >>");
            }
            w.WriteRawLine(" >>");
        });

        // Info dict (deterministic/sanitized; preserves byte-identical goldens when Metadata is null & !isPdfA & !isTagged).
        // ISO 19005-4 §6.1.3 forbids the trailer /Info key unless the catalog has
        // /PieceInfo, so PDF/A-4 files carry no Info dictionary at all and
        // title/author/etc. live exclusively in XMP (veraPDF rule 6.1.3-4).
        int infoId = isPdfA4 ? -1 : store.ReserveId();
        if (infoId > 0)
        store.WriteObject(infoId, w =>
        {
            string producer = (isPdfA || isTagged || isPdfX || options.Metadata is not null) ? "Muonroi.Pdf" : string.Empty;
            w.WriteRaw($"<< /Producer {FormatPdfString(producer, encryptor, infoId)}");
            if (options.Metadata is { } meta)
            {
                if (!string.IsNullOrEmpty(meta.Title))
                    w.WriteRaw($" /Title {FormatPdfString(meta.Title, encryptor, infoId)}");
                else if (isTagged)
                    w.WriteRaw($" /Title {FormatPdfString("Document", encryptor, infoId)}");
                if (!string.IsNullOrEmpty(meta.Author))
                    w.WriteRaw($" /Author {FormatPdfString(meta.Author, encryptor, infoId)}");
                if (!string.IsNullOrEmpty(meta.Subject))
                    w.WriteRaw($" /Subject {FormatPdfString(meta.Subject, encryptor, infoId)}");
                if (!string.IsNullOrEmpty(meta.Keywords))
                    w.WriteRaw($" /Keywords {FormatPdfString(meta.Keywords, encryptor, infoId)}");
                if (!string.IsNullOrEmpty(meta.Creator))
                    w.WriteRaw($" /Creator {FormatPdfString(meta.Creator, encryptor, infoId)}");
            }
            else if (isPdfA || isTagged || isPdfX)
            {
                if (isTagged)
                    w.WriteRaw($" /Title {FormatPdfString("Document", encryptor, infoId)}");
                w.WriteRaw($" /Creator {FormatPdfString("Muonroi.Pdf", encryptor, infoId)}");
            }
            if (isPdfX)
            {
                // ISO 15930-7: Info mirrors the XMP pdfxid:GTS_PDFXVersion and
                // declares trapping (this writer never traps).
                w.WriteRaw($" /GTS_PDFXVersion {FormatPdfString("PDF/X-4:2010", encryptor, infoId)} /Trapped /False");
            }
            w.WriteRaw($" /CreationDate {FormatPdfString(SentinelDateString, encryptor, infoId)}");
            w.WriteRaw($" /ModDate {FormatPdfString(SentinelDateString, encryptor, infoId)}");
            w.WriteRawLine(" >>");
        });

        // Encryption dictionary (ISO 32000-1 V=4 R=4 AES-128 or ISO 32000-2 V=5 R=6 AES-256)
        int encryptObjId = -1;
        if (encryptor is not null)
        {
            encryptObjId = store.ReserveId();
            store.WriteObject(encryptObjId, w =>
            {
                w.WriteRawLine(encryptor.BuildEncryptDictionary());
            });
        }

        // Buffered mode always uses the private, growable stream created in WriteAsync.
        if (effectiveMode == PdfWriterMode.Buffered && destination is MemoryStream buffer)
            store.ReserveBufferedCapacity(buffer);
        return store.FinalizeToStream(destination, catalogId, infoId, encryptObjId, pdfVersion);
    }

    /// <summary>
    /// Structural PDF/A-4 identification check for embedded files under base
    /// PDF/A-4 / PDF/A-4e: PDF header plus XMP <c>pdfaid:part</c> = 4 (element or
    /// attribute form). This verifies the identification claim only; full
    /// conformance of the attachment remains the caller's responsibility
    /// (validate it with <c>PdfValidator</c> / veraPDF).
    /// </summary>
    private static bool IsPdfA4Document(byte[] data)
    {
        if (data.Length < 8 || !data.AsSpan(0, 5).SequenceEqual("%PDF-"u8))
            return false;
        string text = Encoding.Latin1.GetString(data);
        return text.Contains("<pdfaid:part>4</pdfaid:part>", StringComparison.Ordinal)
            || text.Contains("pdfaid:part=\"4\"", StringComparison.Ordinal)
            || text.Contains("pdfaid:part='4'", StringComparison.Ordinal);
    }

    // ── CID font emission ──────────────────────────────────────────────────────

    private static void EmitCidFontObjects(
        IPdfObjectStore store,
        FontObjectIds ids,
        EmbeddedFontInfo fi,
        Dictionary<int, ushort>? cpToNewGid,
        IPdfStreamEncryptor? encryptor)
    {
        byte[] subsetBytes = fi.SubsetBytes.ToArray();
        byte[] compressedFont = CompressFlateDecode(subsetBytes);
        byte[] fontPayload = encryptor is not null
            ? encryptor.EncryptData(compressedFont, ids.FontFileId)
            : compressedFont;
        string baseFontName = $"AAAAAA+{PdfName(fi.Family)}";

        // Read font metrics from subset bytes
        (int unitsPerEm, int ascent, int descent, int capHeight) = ReadFontMetrics(subsetBytes);

        // Build /W array from SortedGids + hmtx
        var gidToAdvance = BuildGidToAdvanceMap(subsetBytes, unitsPerEm);

        // ToUnicode CMap stream
        store.WriteObject(ids.ToUnicodeId, w =>
        {
            byte[] cmap = BuildToUnicodeCMap(fi, cpToNewGid);
            byte[] cmapPayload = encryptor is not null
                ? encryptor.EncryptData(cmap, ids.ToUnicodeId)
                : cmap;
            w.WriteRawLine($"<< /Length {cmapPayload.Length} >>");
            w.WriteRawLine("stream");
            w.WriteBytes(cmapPayload);
            w.WriteRawLine("\nendstream");
        }, isStreamObject: true);

        // FontFile2 stream (FlateDecode-compressed subset TTF)
        store.WriteObject(ids.FontFileId, w =>
        {
            w.WriteRawLine($"<< /Length {fontPayload.Length} /Length1 {subsetBytes.Length} /Filter /FlateDecode >>");
            w.WriteRawLine("stream");
            w.WriteBytes(fontPayload);
            w.WriteRawLine("\nendstream");
        }, isStreamObject: true);

        // FontDescriptor
        int lly = (int)Math.Round(descent * 1000.0 / unitsPerEm);
        int ury = (int)Math.Round(ascent * 1000.0 / unitsPerEm);
        int pdfAscent = ury;
        int pdfDescent = lly;
        int pdfCapHeight = (int)Math.Round(capHeight * 1000.0 / unitsPerEm);

        store.WriteObject(ids.DescriptorId, w =>
        {
            w.WriteRaw($"<< /Type /FontDescriptor /FontName /{baseFontName}");
            w.WriteRaw(" /Flags 4");
            w.WriteRaw($" /FontBBox [0 {pdfDescent} 1000 {pdfAscent}]");
            w.WriteRaw(" /ItalicAngle 0");
            w.WriteRaw($" /Ascent {pdfAscent}");
            w.WriteRaw($" /Descent {pdfDescent}");
            w.WriteRaw($" /CapHeight {(pdfCapHeight > 0 ? pdfCapHeight : 700)}");
            w.WriteRaw(" /StemV 80");
            w.WriteRaw($" /FontFile2 {ids.FontFileId} 0 R");
            w.WriteRawLine(" >>");
        });

        // CIDFont (descendant)
        store.WriteObject(ids.CIDFontId, w =>
        {
            w.WriteRaw($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{baseFontName}");
            w.WriteRaw($" /CIDSystemInfo << /Registry {FormatPdfString("Adobe", encryptor, ids.CIDFontId)} /Ordering {FormatPdfString("Identity", encryptor, ids.CIDFontId)} /Supplement 0 >>");
            w.WriteRaw(" /DW 1000");
            // /W array: sparse format newGid [width].
            // fi.SortedGids contains OLD (pre-subset) GIDs; after subsetting they are renumbered
            // to sequential new GIDs 0..N-1 stored in fi.OldToNewGid.  The rebuilt hmtx (and
            // therefore gidToAdvance) is indexed by the NEW sequential GID, not the old one.
            // Emitting oldGid as the CID would reference nonexistent or wrong glyphs — Bug B.
            if (fi.SortedGids.Count > 0)
            {
                w.WriteRaw(" /W [");
                foreach (ushort oldGid in fi.SortedGids)
                {
                    if (!fi.OldToNewGid.TryGetValue(oldGid, out ushort newGid))
                        continue; // glyph not in subset (should not happen, but skip safely)
                    int width = gidToAdvance.TryGetValue(newGid, out int adv) ? adv : 1000;
                    w.WriteRaw($" {newGid} [{width}]");
                }
                w.WriteRaw(" ]");
            }
            w.WriteRaw($" /FontDescriptor {ids.DescriptorId} 0 R");
            w.WriteRaw(" /CIDToGIDMap /Identity");
            w.WriteRawLine(" >>");
        });

        // Type0 font (top-level)
        store.WriteObject(ids.Type0Id, w =>
        {
            w.WriteRaw($"<< /Type /Font /Subtype /Type0 /BaseFont /{baseFontName}");
            w.WriteRaw(" /Encoding /Identity-H");
            w.WriteRaw($" /DescendantFonts [{ids.CIDFontId} 0 R]");
            w.WriteRaw($" /ToUnicode {ids.ToUnicodeId} 0 R");
            w.WriteRawLine(" >>");
        });
    }

    private static byte[] BuildToUnicodeCMap(
        EmbeddedFontInfo fi,
        Dictionary<int, ushort>? cpToNewGid)
    {
        // Build bfchar entries: newGid → logical Unicode codepoint(s). Shaped
        // glyphs (ligatures, contextual forms) map through GlyphLogicalMap so
        // extraction yields the author's logical text; decomposition components
        // with an empty cluster get no entry and extract as nothing.
        var entries = new List<(ushort NewGid, int[] Cps)>();
        var coveredNewGids = new HashSet<ushort>();

        if (fi.GlyphLogicalMap is not null)
        {
            foreach ((ushort oldGid, int[] cluster) in fi.GlyphLogicalMap)
            {
                // Empty cluster = decomposition component (e.g. an Arabic dot
                // mark split from its base letter): map to the empty string so
                // extraction yields nothing for it instead of U+FFFD.
                if (fi.OldToNewGid.TryGetValue(oldGid, out ushort newGid) &&
                    coveredNewGids.Add(newGid))
                    entries.Add((newGid, cluster));
            }
        }

        if (cpToNewGid != null && cpToNewGid.Count > 0)
        {
            var newGidToCp = new Dictionary<ushort, int>();
            foreach ((int cp, ushort newGid) in cpToNewGid.OrderBy(kvp => kvp.Key))
            {
                if (!newGidToCp.ContainsKey(newGid))
                    newGidToCp[newGid] = cp;
            }

            foreach (ushort oldGid in fi.SortedGids)
            {
                if (fi.OldToNewGid.TryGetValue(oldGid, out ushort newGid) &&
                    !coveredNewGids.Contains(newGid) &&
                    newGidToCp.TryGetValue(newGid, out int cp))
                {
                    coveredNewGids.Add(newGid);
                    entries.Add((newGid, [cp]));
                }
            }
        }
        entries.Sort(static (a, b) => a.NewGid.CompareTo(b.NewGid));

        var sb = new StringBuilder();
        sb.AppendLine("/CIDInit /ProcSet findresource begin");
        sb.AppendLine("12 dict begin");
        sb.AppendLine("begincmap");
        sb.AppendLine("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def");
        sb.AppendLine("/CMapName /Adobe-Identity-UCS def");
        sb.AppendLine("/CMapType 2 def");
        sb.AppendLine("1 begincodespacerange");
        sb.AppendLine("<0000> <FFFF>");
        sb.AppendLine("endcodespacerange");

        // Adobe Tech Note 5014 / ISO 32000-1: max 100 mappings per beginbfchar..endbfchar block.
        const int maxBfCharChunk = 100;
        for (int offset = 0; offset < entries.Count; offset += maxBfCharChunk)
        {
            int count = Math.Min(maxBfCharChunk, entries.Count - offset);
            sb.AppendLine($"{count} beginbfchar");
            for (int k = 0; k < count; k++)
            {
                (ushort newGid, int[] cps) = entries[offset + k];
                sb.AppendLine($"<{newGid:X4}> <{ToUnicodeHex(cps)}>");
            }
            sb.AppendLine("endbfchar");
        }

        sb.AppendLine("endcmap");
        sb.AppendLine("CMapName currentdict /CMap defineresource pop");
        sb.AppendLine("end");
        sb.AppendLine("end");

        return AsciiBytesLf(sb);
    }

    // UTF-16BE hex for a ToUnicode bfchar value. Shaped-glyph clusters and Arabic
    // presentation forms map back to their logical codepoint(s) (ligatures expand
    // to their sequence), and astral codepoints encode as a surrogate pair, so
    // text extraction yields the author's logical text.
    private static string ToUnicodeHex(IReadOnlyList<int> codepoints)
    {
        var sb = new StringBuilder(codepoints.Count * 4);
        Span<char> utf16 = stackalloc char[2];
        foreach (int cp in codepoints)
        {
            IReadOnlyList<int> logical =
                BidiReorderer.TryGetLogicalCodepoints(cp, out var mapped) ? mapped : [cp];
            foreach (int logicalCp in logical)
            {
                if (!Rune.TryCreate(logicalCp, out Rune rune))
                    continue;
                int written = rune.EncodeToUtf16(utf16);
                for (int i = 0; i < written; i++)
                    sb.Append(CultureInfo.InvariantCulture, $"{(int)utf16[i]:X4}");
            }
        }
        return sb.ToString();
    }

    // PDF content & CMap streams MUST use a fixed LF newline. StringBuilder.AppendLine emits
    // Environment.NewLine — CRLF on Windows, LF on Linux — which made the rendered PDF bytes
    // platform-dependent and broke cross-platform golden snapshots (baselines generated on
    // Windows failed on Linux CI; intra-run DeterminismCanary could not catch it). Canonicalize
    // to LF at the byte boundary so output is byte-identical on every OS regardless of which
    // AppendLine produced the break. (The xref/trailer skeleton already hard-codes "\n".)
    private static byte[] AsciiBytesLf(StringBuilder sb)
        => Encoding.ASCII.GetBytes(sb.ToString().Replace("\r\n", "\n"));

    // ── Image XObject emission ────────────────────────────────────────────────

    internal static (int Components, bool AdobeCmyk) JpegInfo(byte[] data)
    {
        int components = 3;
        bool adobe = false;
        int pos = 2;
        while (pos + 4 <= data.Length && data[pos] == 0xFF)
        {
            byte marker = data[pos + 1];
            if (marker == 0xDA) break; // SOS: scan data follows
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos + 2, 2));
            if (segLen < 2 || pos + 2 + segLen > data.Length) break;
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3)
            {
                if (pos + 10 <= data.Length)
                    components = data[pos + 9];
            }
            else if (marker == 0xEE && segLen >= 14
                     && data.AsSpan(pos + 4, 5).SequenceEqual("Adobe"u8))
            {
                adobe = true;
            }
            pos += 2 + segLen;
        }
        return (components, adobe && components == 4);
    }

    private static void EmitImageXObject(IPdfObjectStore store, int objectId, DecodedImage image, IPdfStreamEncryptor? encryptor)
    {
        byte[] data = image.Data.ToArray();
        bool isJpeg = image.ContentType == "image/jpeg" ||
                      (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xD8);
        bool isPng = image.ContentType == "image/png" ||
                     (data.Length >= 4 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47);

        if (isJpeg)
        {
            byte[] jpegPayload = encryptor is not null
                ? encryptor.EncryptData(data, objectId)
                : data;
            // JPEG: passthrough as /DCTDecode. Color space follows the SOF
            // component count: 1=gray, 3=RGB/YCbCr, 4=CMYK/YCCK (Adobe APP14
            // CMYK is stored inverted and needs an inverting /Decode array).
            (int components, bool adobeCmyk) = JpegInfo(data);
            string colorSpace = components switch
            {
                1 => "/DeviceGray",
                4 => "/DeviceCMYK",
                _ => "/DeviceRGB"
            };
            string decode = components == 4 && adobeCmyk ? " /Decode [1 0 1 0 1 0 1 0]" : "";
            store.WriteObject(objectId, w =>
            {
                w.WriteRaw($"<< /Type /XObject /Subtype /Image");
                w.WriteRaw($" /Width {image.Width} /Height {image.Height}");
                w.WriteRaw($" /ColorSpace {colorSpace} /BitsPerComponent 8{decode}");
                w.WriteRaw($" /Filter /DCTDecode /Length {jpegPayload.Length}");
                w.WriteRawLine(" >>");
                w.WriteRawLine("stream");
                w.WriteBytes(jpegPayload);
                w.WriteRawLine("\nendstream");
            }, isStreamObject: true);
        }
        else if (isPng)
        {
            // PNG: decode IDAT, un-filter, re-encode as FlateDecode raw RGB (+ optional /SMask for real alpha)
            (byte[] rawRgb, byte[]? alphaMask) = DecodePngWithAlpha(data, image.Width, image.Height);
            byte[] compressed = CompressFlateDecode(rawRgb);
            byte[] rgbPayload = encryptor is not null
                ? encryptor.EncryptData(compressed, objectId)
                : compressed;

            int smaskId = -1;
            if (alphaMask is not null)
            {
                smaskId = store.ReserveId();
                byte[] compressedAlpha = CompressFlateDecode(alphaMask);
                byte[] alphaPayload = encryptor is not null
                    ? encryptor.EncryptData(compressedAlpha, smaskId)
                    : compressedAlpha;
                store.WriteObject(smaskId, w =>
                {
                    w.WriteRaw("<< /Type /XObject /Subtype /Image");
                    w.WriteRaw($" /Width {image.Width} /Height {image.Height}");
                    w.WriteRaw(" /ColorSpace /DeviceGray /BitsPerComponent 8");
                    w.WriteRaw($" /Filter /FlateDecode /Length {alphaPayload.Length}");
                    w.WriteRawLine(" >>");
                    w.WriteRawLine("stream");
                    w.WriteBytes(alphaPayload);
                    w.WriteRawLine("\nendstream");
                }, isStreamObject: true);
            }

            store.WriteObject(objectId, w =>
            {
                w.WriteRaw($"<< /Type /XObject /Subtype /Image");
                w.WriteRaw($" /Width {image.Width} /Height {image.Height}");
                w.WriteRaw(" /ColorSpace /DeviceRGB /BitsPerComponent 8");
                if (smaskId > 0)
                    w.WriteRaw($" /SMask {smaskId} 0 R");
                w.WriteRaw($" /Filter /FlateDecode /Length {rgbPayload.Length}");
                w.WriteRawLine(" >>");
                w.WriteRawLine("stream");
                w.WriteBytes(rgbPayload);
                w.WriteRawLine("\nendstream");
            }, isStreamObject: true);
        }
        else
        {
            throw new PdfFormatException("IMAGE-FORMAT",
                $"Unsupported image format: {image.ContentType}");
        }
    }

    internal static (byte[] RawRgb, byte[]? AlphaMask) DecodePngWithAlpha(byte[] pngData, int width, int height)
    {
        // Validate PNG magic
        if (pngData.Length < 33)
            throw new PdfFormatException("IMAGE-FORMAT", "PNG too short to parse IHDR");

        byte bitDepth = pngData[24];
        byte colorType = pngData[25];
        byte interlace = pngData[28];

        if (interlace != 0)
            throw new PdfFormatException("PNG-INTERLACED",
                "Interlaced (Adam7) PNG is not supported. Convert to a non-interlaced PNG.");
        if (colorType == 3 && bitDepth is not (1 or 2 or 4 or 8))
            throw new PdfFormatException("PNG-PALETTE-DEPTH",
                $"Palette PNG with bit_depth={bitDepth} is not supported; convert to 1/2/4/8-bit palette or RGB.");
        if (width <= 0 || height <= 0 || (long)width * height > 64L * 1024 * 1024)
            throw new PdfFormatException("IMAGE-FORMAT",
                $"PNG dimensions {width}x{height} are outside the supported range.");

        if (colorType != 0 && colorType != 2 && colorType != 3 && colorType != 4 && colorType != 6)
            throw new PdfFormatException("IMAGE-FORMAT",
                $"Unsupported PNG: color_type={colorType} bit_depth={bitDepth}. Supported: 8-bit grayscale (type 0), grayscale+alpha (type 4), RGB (type 2), palette (type 3), RGBA (type 6).");

        var idatPayload = new List<byte>();
        byte[]? plteData = null;
        byte[]? trnsData = null;

        int pos = 8;
        while (pos + 8 <= pngData.Length)
        {
            uint chunkLenRaw = BinaryPrimitives.ReadUInt32BigEndian(pngData.AsSpan(pos, 4));
            string chunkType = Encoding.ASCII.GetString(pngData, pos + 4, 4);
            int dataStart = pos + 8;
            // Bounds-check as unsigned: a crafted length near 2^32 must not wrap
            // negative and stall the loop (pos would never advance).
            if (chunkLenRaw > (uint)(pngData.Length - dataStart))
                throw new PdfFormatException("IMAGE-FORMAT",
                    $"PNG chunk '{chunkType}' length {chunkLenRaw} exceeds remaining data.");
            int chunkLen = (int)chunkLenRaw;
            int dataEnd = dataStart + chunkLen;

            switch (chunkType)
            {
                case "PLTE":
                    plteData = pngData[dataStart..dataEnd];
                    break;
                case "tRNS":
                    trnsData = pngData[dataStart..dataEnd];
                    break;
                case "IDAT":
                    idatPayload.AddRange(pngData.AsSpan(dataStart, chunkLen));
                    break;
                case "IEND":
                    goto doneChunks;
            }

            pos += 8 + chunkLen + 4;
        }

        doneChunks:

        if (idatPayload.Count == 0)
            throw new PdfFormatException("IMAGE-FORMAT", "PNG has no IDAT chunks");

        byte[] idatBytes = idatPayload.ToArray();
        // Cap decompression at the expected scanline size (+1 sentinel) so a
        // crafted IDAT (zip bomb) cannot expand unboundedly.
        int bytesPerPixel = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 4 };
        // Sub-byte palette rows pack several indices per byte (CBDT emoji PNGs
        // are commonly 4-bit palette).
        long rowBytes = colorType == 3
            ? ((long)width * bitDepth + 7) / 8
            : (long)width * bytesPerPixel;
        long expectedScanlines = (long)height * (1 + rowBytes);
        byte[] filteredScanlines;
        using (var idatStream = new MemoryStream(idatBytes))
        using (var zlib = new ZLibStream(idatStream, CompressionMode.Decompress))
        using (var outMs = new MemoryStream())
        {
            byte[] buffer = new byte[81920];
            int read;
            while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (outMs.Length + read > expectedScanlines + 1)
                    throw new PdfFormatException("IMAGE-FORMAT",
                        $"PNG decompressed data exceeds expected {expectedScanlines} bytes for {width}x{height}.");
                outMs.Write(buffer, 0, read);
            }
            filteredScanlines = outMs.ToArray();
        }

        return colorType switch
        {
            0 => (DecodePngGray(filteredScanlines, width, height), null),
            2 => (DecodePngRgb(filteredScanlines, width, height), null),
            3 => DecodePngPaletteWithAlpha(filteredScanlines, width, height, plteData, trnsData, bitDepth),
            4 => DecodePngGrayAlphaWithMask(filteredScanlines, width, height),
            6 => DecodePngRgbaWithMask(filteredScanlines, width, height),
            _ => throw new PdfFormatException("IMAGE-FORMAT", $"Unreachable color_type={colorType}")
        };
    }

    /// <summary>
    /// Decode 8-bit RGB (color_type=2) PNG scanlines to raw RGB pixel buffer.
    /// </summary>
    private static byte[] DecodePngRgb(byte[] filteredScanlines, int width, int height)
    {
        int bytesPerRow = width * 3;
        int rowStride = bytesPerRow + 1; // +1 for filter byte
        byte[] rawPixels = new byte[height * bytesPerRow];
        byte[] prevRow = new byte[bytesPerRow];

        for (int row = 0; row < height; row++)
        {
            int srcRowStart = row * rowStride;
            if (srcRowStart >= filteredScanlines.Length) break;

            byte filterType = filteredScanlines[srcRowStart];
            int dstRowStart = row * bytesPerRow;

            int copyLen = Math.Min(bytesPerRow, filteredScanlines.Length - srcRowStart - 1);
            for (int x = 0; x < copyLen; x++)
                rawPixels[dstRowStart + x] = filteredScanlines[srcRowStart + 1 + x];

            byte[] curRow = rawPixels.AsSpan(dstRowStart, bytesPerRow).ToArray();
            ApplyPngUnFilter(filterType, curRow, prevRow, bytesPerRow, 3);
            curRow.CopyTo(rawPixels, dstRowStart);
            prevRow = curRow;
        }

        return rawPixels;
    }

    private static (byte[] RawRgb, byte[]? AlphaMask) DecodePngPaletteWithAlpha(
        byte[] filteredScanlines,
        int width,
        int height,
        byte[]? plteData,
        byte[]? trnsData,
        int bitDepth = 8)
    {
        if (plteData == null || plteData.Length < 3)
            throw new PdfFormatException("IMAGE-FORMAT", "Palette PNG (color_type=3) has no PLTE chunk.");

        int paletteCount = plteData.Length / 3;
        int packedRowBytes = (width * bitDepth + 7) / 8;
        int rowStride = packedRowBytes + 1;
        byte[] rawPixels = new byte[height * width * 3];
        byte[]? alphaMask = trnsData is { Length: > 0 } ? new byte[height * width] : null;
        bool hasTransparency = false;
        byte[] prevRow = new byte[packedRowBytes];

        for (int row = 0; row < height; row++)
        {
            int srcRowStart = row * rowStride;
            if (srcRowStart >= filteredScanlines.Length) break;

            byte filterType = filteredScanlines[srcRowStart];
            byte[] packedRow = new byte[packedRowBytes];
            int copyLen = Math.Min(packedRowBytes, filteredScanlines.Length - srcRowStart - 1);
            for (int x = 0; x < copyLen; x++)
                packedRow[x] = filteredScanlines[srcRowStart + 1 + x];

            ApplyPngUnFilter(filterType, packedRow, prevRow, packedRowBytes, 1);
            prevRow = packedRow;

            // Unpack sub-byte palette indices (MSB first) to one index per pixel.
            byte[] curRow = new byte[width];
            if (bitDepth == 8)
            {
                Array.Copy(packedRow, curRow, Math.Min(width, packedRowBytes));
            }
            else
            {
                int mask = (1 << bitDepth) - 1;
                for (int x = 0; x < width; x++)
                {
                    int bitPos = x * bitDepth;
                    int shift = 8 - bitDepth - (bitPos % 8);
                    curRow[x] = (byte)((packedRow[bitPos / 8] >> shift) & mask);
                }
            }

            int dstRowStart = row * width * 3;
            int alphaRowStart = row * width;
            for (int x = 0; x < width; x++)
            {
                int idx = curRow[x];
                if (idx >= paletteCount) idx = paletteCount - 1;

                rawPixels[dstRowStart + x * 3]     = plteData[idx * 3];
                rawPixels[dstRowStart + x * 3 + 1] = plteData[idx * 3 + 1];
                rawPixels[dstRowStart + x * 3 + 2] = plteData[idx * 3 + 2];

                if (alphaMask is not null && trnsData is not null)
                {
                    byte a = idx < trnsData.Length ? trnsData[idx] : (byte)255;
                    alphaMask[alphaRowStart + x] = a;
                    if (a < 255) hasTransparency = true;
                }
            }

            prevRow = curRow;
        }

        return (rawPixels, hasTransparency ? alphaMask : null);
    }

    private static (byte[] RawRgb, byte[]? AlphaMask) DecodePngRgbaWithMask(byte[] filteredScanlines, int width, int height)
    {
        const int bpp = 4;
        int bytesPerFilteredRow = width * bpp;
        int rowStride = bytesPerFilteredRow + 1;
        byte[] rawPixels = new byte[height * width * 3];
        byte[] alphaMask = new byte[height * width];
        bool hasTransparency = false;
        byte[] prevRow = new byte[bytesPerFilteredRow];

        for (int row = 0; row < height; row++)
        {
            int srcRowStart = row * rowStride;
            if (srcRowStart >= filteredScanlines.Length) break;

            byte filterType = filteredScanlines[srcRowStart];
            byte[] curRow = new byte[bytesPerFilteredRow];
            int copyLen = Math.Min(bytesPerFilteredRow, filteredScanlines.Length - srcRowStart - 1);
            for (int x = 0; x < copyLen; x++)
                curRow[x] = filteredScanlines[srcRowStart + 1 + x];

            ApplyPngUnFilter(filterType, curRow, prevRow, bytesPerFilteredRow, bpp);

            int dstRowStart = row * width * 3;
            int alphaRowStart = row * width;
            for (int x = 0; x < width; x++)
            {
                rawPixels[dstRowStart + x * 3]     = curRow[x * bpp];
                rawPixels[dstRowStart + x * 3 + 1] = curRow[x * bpp + 1];
                rawPixels[dstRowStart + x * 3 + 2] = curRow[x * bpp + 2];
                byte a = curRow[x * bpp + 3];
                alphaMask[alphaRowStart + x] = a;
                if (a < 255) hasTransparency = true;
            }

            prevRow = curRow;
        }

        return (rawPixels, hasTransparency ? alphaMask : null);
    }

    /// <summary>
    /// Decode 8-bit grayscale (color_type=0) PNG scanlines to raw RGB pixel buffer.
    /// Each pixel is a single gray sample, expanded to R=G=B=gray.
    /// </summary>
    private static byte[] DecodePngGray(byte[] filteredScanlines, int width, int height)
    {
        const int bpp = 1; // bytes per pixel: single gray sample
        int bytesPerFilteredRow = width * bpp;
        int rowStride = bytesPerFilteredRow + 1; // +1 for filter byte
        byte[] rawPixels = new byte[height * width * 3];
        byte[] prevRow = new byte[bytesPerFilteredRow];

        for (int row = 0; row < height; row++)
        {
            int srcRowStart = row * rowStride;
            if (srcRowStart >= filteredScanlines.Length) break;

            byte filterType = filteredScanlines[srcRowStart];

            byte[] curRow = new byte[bytesPerFilteredRow];
            int copyLen = Math.Min(bytesPerFilteredRow, filteredScanlines.Length - srcRowStart - 1);
            for (int x = 0; x < copyLen; x++)
                curRow[x] = filteredScanlines[srcRowStart + 1 + x];

            ApplyPngUnFilter(filterType, curRow, prevRow, bytesPerFilteredRow, bpp);

            int dstRowStart = row * width * 3;
            for (int x = 0; x < width; x++)
            {
                byte gray = curRow[x];
                rawPixels[dstRowStart + x * 3]     = gray;
                rawPixels[dstRowStart + x * 3 + 1] = gray;
                rawPixels[dstRowStart + x * 3 + 2] = gray;
            }

            prevRow = curRow;
        }

        return rawPixels;
    }

    private static (byte[] RawRgb, byte[]? AlphaMask) DecodePngGrayAlphaWithMask(byte[] filteredScanlines, int width, int height)
    {
        const int bpp = 2;
        int bytesPerFilteredRow = width * bpp;
        int rowStride = bytesPerFilteredRow + 1;
        byte[] rawPixels = new byte[height * width * 3];
        byte[] alphaMask = new byte[height * width];
        bool hasTransparency = false;
        byte[] prevRow = new byte[bytesPerFilteredRow];

        for (int row = 0; row < height; row++)
        {
            int srcRowStart = row * rowStride;
            if (srcRowStart >= filteredScanlines.Length) break;

            byte filterType = filteredScanlines[srcRowStart];
            byte[] curRow = new byte[bytesPerFilteredRow];
            int copyLen = Math.Min(bytesPerFilteredRow, filteredScanlines.Length - srcRowStart - 1);
            for (int x = 0; x < copyLen; x++)
                curRow[x] = filteredScanlines[srcRowStart + 1 + x];

            ApplyPngUnFilter(filterType, curRow, prevRow, bytesPerFilteredRow, bpp);

            int dstRowStart = row * width * 3;
            int alphaRowStart = row * width;
            for (int x = 0; x < width; x++)
            {
                byte gray = curRow[x * bpp];
                rawPixels[dstRowStart + x * 3]     = gray;
                rawPixels[dstRowStart + x * 3 + 1] = gray;
                rawPixels[dstRowStart + x * 3 + 2] = gray;
                byte a = curRow[x * bpp + 1];
                alphaMask[alphaRowStart + x] = a;
                if (a < 255) hasTransparency = true;
            }

            prevRow = curRow;
        }

        return (rawPixels, hasTransparency ? alphaMask : null);
    }

    private static void ApplyPngUnFilter(byte filterType, byte[] row, byte[] prev, int rowLen, int bpp)
    {
        switch (filterType)
        {
            case 0: // None
                break;
            case 1: // Sub
                for (int x = bpp; x < rowLen; x++)
                    row[x] = (byte)(row[x] + row[x - bpp]);
                break;
            case 2: // Up
                for (int x = 0; x < rowLen; x++)
                    row[x] = (byte)(row[x] + prev[x]);
                break;
            case 3: // Average
                for (int x = 0; x < rowLen; x++)
                {
                    int a = x >= bpp ? row[x - bpp] : 0;
                    int b = prev[x];
                    row[x] = (byte)(row[x] + (a + b) / 2);
                }
                break;
            case 4: // Paeth
                for (int x = 0; x < rowLen; x++)
                {
                    int a = x >= bpp ? row[x - bpp] : 0;
                    int b = prev[x];
                    int c = x >= bpp ? prev[x - bpp] : 0;
                    row[x] = (byte)(row[x] + PaethPredictor(a, b, c));
                }
                break;
            default:
                throw new PdfFormatException("IMAGE-FORMAT",
                    $"Unsupported PNG filter type: {filterType}. Only filter types 0-4 are supported.");
        }
    }

    private static int PaethPredictor(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        if (pb <= pc) return b;
        return c;
    }

    // ── content stream builder ────────────────────────────────────────────────

    // Phase 14: build an inline PDF axial-shading dictionary (ShadingType 2) for a linear-gradient
    // background. /Coords are absolute page coordinates spanning the CSS gradient line; the content
    // stream clips to the box rect then paints with `sh`. Stop positions are normalized so the ends
    // pin to 0/1 (a documented v1 approximation for offset start/end stops).
    private static string BuildAxialShadingDict(LinearGradient g, Rect rect, float pageHeightPt)
    {
        float w = rect.Width;
        float h = rect.Height;
        float bgX = rect.X;
        float bgY = pageHeightPt - rect.Y - rect.Height;
        double cx = bgX + w / 2.0;
        double cy = bgY + h / 2.0;

        double theta = g.AngleDegrees * Math.PI / 180.0;
        double dirX = Math.Sin(theta);
        double dirY = Math.Cos(theta); // PDF y-up: 0°→+y (to top), 90°→+x (to right)
        double len = Math.Abs(w * Math.Sin(theta)) + Math.Abs(h * Math.Cos(theta));
        double half = len / 2.0;
        double x0 = cx - dirX * half;
        double y0 = cy - dirY * half;
        double x1 = cx + dirX * half;
        double y1 = cy + dirY * half;

        IReadOnlyList<GradientStop> stops = g.Stops;
        int n = stops.Count;
        var pos = new float[n];
        for (int i = 0; i < n; i++)
            pos[i] = stops[i].Position ?? (n == 1 ? 0f : (float)i / (n - 1));
        pos[0] = 0f;
        pos[n - 1] = 1f;
        for (int i = 1; i < n; i++)
            if (pos[i] < pos[i - 1]) pos[i] = pos[i - 1];

        var colors = new (float R, float G, float B)[n];
        for (int i = 0; i < n; i++)
            colors[i] = ParseColor(stops[i].Color);

        var sb = new StringBuilder();
        sb.Append("<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [");
        sb.Append(Num(x0)); sb.Append(' '); sb.Append(Num(y0)); sb.Append(' ');
        sb.Append(Num(x1)); sb.Append(' '); sb.Append(Num(y1));
        sb.Append("] /Domain [0 1] /Function ");
        sb.Append(BuildStitchingFunction(colors, pos));
        sb.Append(" /Extend [true true] >>");
        return sb.ToString();

        static string Num(double v) => v.ToString("F4", CultureInfo.InvariantCulture);
    }

    // Phase 15: build an inline PDF radial-shading dictionary (ShadingType 3) for a radial-gradient
    // background. For a circle: /Coords = [cx cy 0 cx cy r] (two concentric circles, r0=0,
    // r1=farthest-corner). For an ellipse: /Coords = [0 0 0 0 0 1] (unit circle at origin), and the
    // caller emits an anisotropic CTM [rx 0 0 ry cx cy cm] in the content stream BEFORE calling sh.
    // Out param ellipseCm is null for circle, non-null for ellipse.
    private static string BuildRadialShadingDict(
        RadialGradient g, Rect rect, float pageHeightPt, out string? ellipseCm)
    {
        float w = rect.Width;
        float h = rect.Height;
        float bgX = rect.X;
        float bgY = pageHeightPt - rect.Y - rect.Height;  // PDF y-up: bottom-left of box

        // Center in PDF coords (y-up). CSS PositionY=0 is top → PDF cy = bgY + h.
        double cx = bgX + g.PositionX * w;
        double cy = bgY + (1.0 - g.PositionY) * h;  // y-flip: CSS top=0 → PDF bottom

        IReadOnlyList<GradientStop> stops = g.Stops;
        int n = stops.Count;
        var pos = new float[n];
        for (int i = 0; i < n; i++)
            pos[i] = stops[i].Position ?? (n == 1 ? 0f : (float)i / (n - 1));
        pos[0] = 0f;
        pos[n - 1] = 1f;
        for (int i = 1; i < n; i++)
            if (pos[i] < pos[i - 1]) pos[i] = pos[i - 1];

        var colors = new (float R, float G, float B)[n];
        for (int i = 0; i < n; i++)
            colors[i] = ParseColor(stops[i].Color);

        var sb = new StringBuilder();
        if (string.Equals(g.Shape, "circle", StringComparison.OrdinalIgnoreCase))
        {
            // Farthest-corner radius: distance from center to farthest box corner (P4 — NOT half-dimensions).
            double r = Math.Max(
                Math.Max(Dist(cx, cy, bgX, bgY),         Dist(cx, cy, bgX + w, bgY)),
                Math.Max(Dist(cx, cy, bgX, bgY + h),     Dist(cx, cy, bgX + w, bgY + h)));

            sb.Append("<< /ShadingType 3 /ColorSpace /DeviceRGB /Coords [");
            sb.Append(Num(cx)); sb.Append(' '); sb.Append(Num(cy)); sb.Append(" 0 ");
            sb.Append(Num(cx)); sb.Append(' '); sb.Append(Num(cy)); sb.Append(' '); sb.Append(Num(r));
            sb.Append("] /Domain [0 1] /Function ");
            sb.Append(BuildStitchingFunction(colors, pos));
            sb.Append(" /Extend [true true] >>");
            ellipseCm = null;
        }
        else  // ellipse (CSS default)
        {
            // Unit-circle shading; the content stream applies an anisotropic CTM before sh.
            sb.Append("<< /ShadingType 3 /ColorSpace /DeviceRGB /Coords [0 0 0 0 0 1]");
            sb.Append(" /Domain [0 1] /Function ");
            sb.Append(BuildStitchingFunction(colors, pos));
            sb.Append(" /Extend [true true] >>");

            // Farthest-corner ellipse radii (A2): max distance along each axis.
            double rx = Math.Max(Math.Abs(cx - bgX), Math.Abs(cx - (bgX + w)));
            double ry = Math.Max(Math.Abs(cy - bgY), Math.Abs(cy - (bgY + h)));
            // Anisotropic scale + translate to place and stretch the unit circle onto the ellipse.
            ellipseCm = $"{Num(rx)} 0 0 {Num(ry)} {Num(cx)} {Num(cy)} cm";
        }
        return sb.ToString();

        static double Dist(double x1, double y1, double x2, double y2) =>
            Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));
        static string Num(double v) => v.ToString("F4", CultureInfo.InvariantCulture);
    }

    private static string BuildStitchingFunction((float R, float G, float B)[] colors, float[] pos)
    {
        int n = colors.Length;
        if (n == 2)
            return Exp(colors[0], colors[1]);

        var sb = new StringBuilder();
        sb.Append("<< /FunctionType 3 /Domain [0 1] /Functions [");
        for (int i = 0; i < n - 1; i++)
        {
            sb.Append(Exp(colors[i], colors[i + 1]));
            if (i < n - 2) sb.Append(' ');
        }
        sb.Append("] /Bounds [");
        for (int i = 1; i < n - 1; i++)
        {
            sb.Append(pos[i].ToString("F4", CultureInfo.InvariantCulture));
            if (i < n - 2) sb.Append(' ');
        }
        sb.Append("] /Encode [");
        for (int i = 0; i < n - 1; i++)
        {
            sb.Append("0 1");
            if (i < n - 2) sb.Append(' ');
        }
        sb.Append("] >>");
        return sb.ToString();

        static string Exp((float R, float G, float B) c0, (float R, float G, float B) c1) =>
            $"<< /FunctionType 2 /Domain [0 1] /C0 [{Col(c0)}] /C1 [{Col(c1)}] /N 1 >>";

        static string Col((float R, float G, float B) c) =>
            $"{c.R.ToString("F4", CultureInfo.InvariantCulture)} " +
            $"{c.G.ToString("F4", CultureInfo.InvariantCulture)} " +
            $"{c.B.ToString("F4", CultureInfo.InvariantCulture)}";
    }

    // Phase 15: emit a `cm` operator for an affine matrix [a b c d e f].
    private static void AppendCm(
        StringBuilder sb, (double A, double B, double C, double D, double E, double F) m)
    {
        sb.Append(m.A.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
        sb.Append(m.B.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
        sb.Append(m.C.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
        sb.Append(m.D.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
        sb.Append(m.E.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
        sb.Append(m.F.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" cm");
    }

    // Each coordinate can occur four times. Format once per cell, preserving the
    // original F4 rounding and stroke order. Even -float.MaxValue fits in 46 chars.
    private static void AppendCellEdges(StringBuilder sb, float x1, float x2, float y1, float y2,
        bool top, bool bottom, bool left, bool right)
    {
        static ReadOnlySpan<char> Coordinate(float value, Span<char> buffer)
        {
            if (!value.TryFormat(buffer, out int count, "F4", CultureInfo.InvariantCulture))
                throw new InvalidOperationException("PDF cell coordinate exceeds the formatting buffer.");
            return buffer[..count];
        }

        static void Stroke(StringBuilder output, ReadOnlySpan<char> x, ReadOnlySpan<char> y,
            ReadOnlySpan<char> endX, ReadOnlySpan<char> endY) =>
            output.Append(x).Append(' ').Append(y).Append(" m ")
                .Append(endX).Append(' ').Append(endY).AppendLine(" l S");

        var l = Coordinate(x1, stackalloc char[48]);
        var r = Coordinate(x2, stackalloc char[48]);
        var t = Coordinate(y1, stackalloc char[48]);
        var b = Coordinate(y2, stackalloc char[48]);
        if (top) Stroke(sb, l, t, r, t);
        if (bottom) Stroke(sb, l, b, r, b);
        if (left) Stroke(sb, l, b, l, t);
        if (right) Stroke(sb, r, b, r, t);
    }

    // Format a PDF number without allocating a string (hot path: every word/cell).
    private static void AppendNum(StringBuilder sb, float value, string format)
    {
        Span<char> buffer = stackalloc char[48];
        if (value.TryFormat(buffer, out int count, format, CultureInfo.InvariantCulture))
            sb.Append(buffer[..count]);
        else
            sb.Append(value.ToString(format, CultureInfo.InvariantCulture));
    }

    private static void AppendHex4(StringBuilder sb, ushort value)
    {
        const string Hex = "0123456789ABCDEF";
        Span<char> buffer = stackalloc char[4];
        buffer[0] = Hex[(value >> 12) & 0xF];
        buffer[1] = Hex[(value >> 8) & 0xF];
        buffer[2] = Hex[(value >> 4) & 0xF];
        buffer[3] = Hex[value & 0xF];
        sb.Append(buffer);
    }

    // Emits a shaped run as glyph groups in logical order (extraction order),
    // each group absolutely positioned at its visual X. Contiguous glyphs with
    // the same baseline share one Tj; marks/ligatures/RTL groups get their own Tm.
    private static void EmitShapedGlyphs(
        StringBuilder sb, PositionedElement el, InlineBox inline, ShapedRun run,
        EmbeddedFontInfo embeddedFont, float pdfXt, float pdfYt,
        Func<PositionedElement, (double A, double B, double C, double D, double E, double F)?> transformFor)
    {
        float scale = inline.FontSize / run.UnitsPerEm;
        int i = 0;
        while (i < run.Glyphs.Count)
        {
            if (run.Glyphs[i].Hidden)
            {
                i++;
                continue;
            }
            int groupStart = i;
            int expectedNextX = run.Glyphs[i].VisualDrawX + run.Glyphs[i].Advance;
            i++;
            while (i < run.Glyphs.Count)
            {
                if (run.Glyphs[i].Hidden)
                {
                    i++;
                    continue;
                }
                if (run.Glyphs[i].VisualDrawX != expectedNextX ||
                    run.Glyphs[i].YOffset != run.Glyphs[groupStart].YOffset)
                    break;
                expectedNextX = run.Glyphs[i].VisualDrawX + run.Glyphs[i].Advance;
                i++;
            }

            float gx = pdfXt + run.Glyphs[groupStart].VisualDrawX * scale;
            float gy = pdfYt + run.Glyphs[groupStart].YOffset * scale;
            if (transformFor(el) is { } tRot)
            {
                double ex = tRot.A * gx + tRot.C * gy + tRot.E;
                double fy = tRot.B * gx + tRot.D * gy + tRot.F;
                sb.Append(tRot.A.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(tRot.B.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(tRot.C.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(tRot.D.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(ex.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(fy.ToString("F4", CultureInfo.InvariantCulture));
                sb.AppendLine(" Tm");
            }
            else
            {
                sb.Append((el.Italic ?? inline.Italic) ? "1 0 0.2 1 " : "1 0 0 1 ");
                AppendNum(sb, gx, "F4"); sb.Append((char)32);
                AppendNum(sb, gy, "F4"); sb.AppendLine(" Tm");
            }

            sb.Append('<');
            for (int k = groupStart; k < i; k++)
            {
                if (run.Glyphs[k].Hidden)
                    continue;
                if (embeddedFont.OldToNewGid.TryGetValue(run.Glyphs[k].Gid, out ushort newGid))
                    AppendHex4(sb, newGid);
                else
                    sb.Append("0000");
            }
            sb.AppendLine("> Tj");
        }
    }

    // Emits CBDT color glyphs as image XObjects on the baseline, wrapped in
    // /ActualText so extraction yields the logical emoji sequence.
    private static void EmitColorGlyphs(
        StringBuilder sb, PositionedElement el, InlineBox inline, string renderText,
        ShapedRun run, EmbeddedFontInfo embeddedFont,
        Dictionary<(string, ushort), string> colorResByFamilyGid,
        float pdfXt, float pdfYt,
        Func<float, string?> gsFor,
        Func<PositionedElement, (double A, double B, double C, double D, double E, double F)?> transformFor)
    {
        float scale = inline.FontSize / run.UnitsPerEm;
        sb.Append("1 0 0 1 ");
        AppendNum(sb, pdfXt, "F4"); sb.Append((char)32);
        AppendNum(sb, pdfYt, "F4"); sb.AppendLine(" Tm");
        sb.AppendLine("ET");
        sb.Append("/Span << /ActualText <FEFF");
        foreach (char c in renderText)
            sb.Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
        sb.AppendLine("> >> BDC");
        foreach (ShapedGlyphItem glyph in run.Glyphs)
        {
            if (glyph.Hidden || embeddedFont.ColorGlyphs is null ||
                !embeddedFont.ColorGlyphs.TryGetValue(glyph.Gid, out ColorGlyphImage? image) ||
                !colorResByFamilyGid.TryGetValue((embeddedFont.Family, glyph.Gid),
                    out string? resName))
                continue;
            float pxScale = inline.FontSize / image.StrikePpem;
            float w = image.WidthPx * pxScale;
            float h = image.HeightPx * pxScale;
            float x = pdfXt + glyph.VisualDrawX * scale + image.BearingXPx * pxScale;
            float y = pdfYt + glyph.YOffset * scale +
                      (image.BearingYPx - image.HeightPx) * pxScale;
            sb.AppendLine("q");
            if (gsFor(el.Source?.Opacity ?? 1f) is { } gs)
                sb.AppendLine($"/{gs} gs");
            if (transformFor(el) is { } tRot)
                AppendCm(sb, tRot);
            AppendNum(sb, w, "F4"); sb.Append(" 0 0 ");
            AppendNum(sb, h, "F4"); sb.Append((char)32);
            AppendNum(sb, x, "F4"); sb.Append((char)32);
            AppendNum(sb, y, "F4"); sb.AppendLine(" cm");
            sb.AppendLine($"/{resName} Do");
            sb.AppendLine("Q");
        }
        sb.AppendLine("EMC");
        sb.AppendLine("BT");
    }

    private static void BuildContentStream(
        StringBuilder sb,
        ZLibStream zlib,
        PositionedPage page,
        int pageIndex,
        float pageHeightPt,
        Dictionary<string, string> familyToResName,
        Dictionary<string, string> srcToResName,
        Dictionary<string, Dictionary<int, ushort>> cpToNewGidMap,
        Dictionary<PositionedElement, string> gradientResNames,
        Dictionary<PositionedElement, string> radialEllipseCms,
        Dictionary<int, string> extGStateByKey,
        PdfStructureTreeBuilder? structTree,
        Dictionary<string, EmbeddedFontInfo> embeddedByFamily,
        Dictionary<string, TrueTypeFontFace?> faceByFamily,
        Dictionary<(string, ushort), string> colorResByFamilyGid)
    {
        string? GsFor(float alpha)
        {
            if (alpha >= 0.999f || extGStateByKey.Count == 0) return null;
            int key = (int)MathF.Round(Math.Clamp(alpha, 0f, 1f) * 1000f);
            return extGStateByKey.TryGetValue(key, out string? rn) ? rn : null;
        }
        // Phase 15: resolve each transform group's pivot (PDF coords, y-up) from its origin block's
        // rect (the element whose Source has HasTransform=true). Descendant elements share the same
        // TransformGroup reference so the block + its text transform as one rigid group.
        var transformPivots = new Dictionary<TransformGroup, (double Px, double Py)>();
        foreach (PositionedElement el in page.Elements)
        {
            if (el.Source is { HasTransform: true, TransformGroup: { } originGroup })
            {
                double px = el.Position.X + el.Position.Width / 2.0;
                double py = pageHeightPt - (el.Position.Y + el.Position.Height / 2.0);
                transformPivots[originGroup] = (px, py);
            }
        }

        // Tagged output: everything that is not real content (backgrounds, borders,
        // shadows, decorations, running header/footer paint) must be marked as an
        // artifact (ISO 14289-1 §7.1 / ISO 14289-2 §8.2.2). Keep an /Artifact BMC
        // open for the whole page and close/reopen it around each real-content
        // BDC…EMC sequence (text, Figure).
        if (structTree is not null)
            sb.Append(PdfStructureTreeBuilder.BeginArtifact());
        sb.AppendLine("BT");

        // Table-cell geometry for structure grouping: words whose centre falls in
        // a TableCellBox rect share that cell's group id; the cell's Y is the row id.
        List<(float X, float Y, float W, float H)>? cellRects = null;
        if (structTree is not null)
        {
            cellRects = [];
            foreach (PositionedElement el in page.Elements)
            {
                if (el.Source is TableCellBox)
                    cellRects.Add((el.Position.X, el.Position.Y, el.Position.Width, el.Position.Height));
            }
            if (cellRects.Count == 0)
                cellRects = null;
        }
        (int GroupId, int RowId) CellGroupFor(PositionedElement el)
        {
            if (cellRects is null) return (-1, -1);
            float cx = el.Position.X + el.Position.Width / 2f;
            float cy = el.Position.Y + el.Position.Height / 2f;
            for (int i = 0; i < cellRects.Count; i++)
            {
                (float x, float y, float w, float h) = cellRects[i];
                if (cx >= x - 1f && cx <= x + w + 1f && cy >= y - 1f && cy <= y + h + 1f)
                {
                    int rowId = pageIndex * 1_000_000 + (int)MathF.Round(y * 10f);
                    return (pageIndex * 1_000_000 + i, rowId);
                }
            }
            return (-1, -1);
        }

        // Returns the pivot-composed PDF affine matrix for an element that belongs to a transform
        // group, or null if no transform applies. The CSS-space matrix from TransformGroup is composed
        // with the box-center pivot (T(px,py)*M_css*T(-px,-py)) here at write time using PDF coords.
        (double A, double B, double C, double D, double E, double F)? TransformFor(PositionedElement el)
        {
            if (el.Source?.TransformGroup is { } grp
                && grp.Matrix is { Length: 6 } m
                && transformPivots.TryGetValue(grp, out (double Px, double Py) p))
            {
                // Apply pivot composition in PDF space: T(px,py) * M_css * T(-px,-py).
                // T(-px,-py) pre-translates to origin, M_css applies, T(px,py) translates back.
                // For rotation: the CSS matrix [cosA, sinA, -sinA, cosA, 0, 0] must have the
                // PDF y-up flip applied. CSS y-down means sinA terms must be negated for PDF y-up.
                // Apply the flip: negate b and c (the mixed-axis terms) to account for PDF y-inversion.
                double a = m[0], b = -m[1], c = -m[2], d = m[3];
                // CSS translation (m[4]=tx, m[5]=ty) carried into PDF space: tx is unchanged
                // (x-axis shared), ty is negated (CSS +y is down, PDF +y is up). Without these the
                // pivot composition silently dropped translate()/matrix() translation, emitting an
                // identity cm for transform:translate(...) (Phase 15 fix).
                double tx = m[4], ty = -m[5];
                // Pivot composition with y-flipped matrix: T(px,py) * M_css * T(-px,-py), plus the
                // matrix's own translation. For a pure translate the pivot terms cancel, leaving (tx,ty);
                // for rotate/scale (tx=ty=0) this reduces to the validated Phase 14 formula.
                double e = tx + p.Px - p.Px * a - p.Py * c;
                double f = ty + p.Py - p.Px * b - p.Py * d;
                return (a, b, c, d, e, f);
            }
            return null;
        }

        string? currentFamily = null;
        float currentSize = 0f;
        string? lastColorCss = null;
        (float R, float G, float B) lastColor = default;
        string? lastBorderCss = null;
        (float R, float G, float B, float A) lastBorderColor = default;

        // CSS z-index stacking order: only apply stable sort when at least one element declares z-index.
        bool hasAnyZIndex = false;
        foreach (PositionedElement item in page.Elements)
        {
            if (item.Source?.ZIndex is not null)
            {
                hasAnyZIndex = true;
                break;
            }
        }
        IEnumerable<PositionedElement> orderedElements = hasAnyZIndex
            ? page.Elements.OrderBy(e => e.Source?.ZIndex ?? 0)
            : page.Elements;

        foreach (PositionedElement el in orderedElements)
        {
            // Drain at complete element boundaries so CRLF pairs stay together.
            // Keep a single compression stream and graphics state for the whole page.
            if (sb.Length >= 16 * 1024)
            {
                WriteCommands(sb, zlib);
                if (sb.Capacity > 32 * 1024)
                    sb.Clear();
                else
                    sb.Clear();
            }

            // CSS box-shadow (outer shadows drawn behind box background)
            if (el.Source?.BoxShadows is { Count: > 0 } boxShadows)
            {
                bool hasOuter = false;
                foreach (BoxShadowLayer s in boxShadows)
                    if (!s.Inset) { hasOuter = true; break; }
                if (hasOuter)
                {
                    sb.AppendLine("ET");
                    float bx = el.Position.X;
                    float by = pageHeightPt - el.Position.Y - el.Position.Height;
                    float bw = el.Position.Width;
                    float bh = el.Position.Height;
                    for (int si = boxShadows.Count - 1; si >= 0; si--)
                    {
                        BoxShadowLayer sh = boxShadows[si];
                        if (sh.Inset) continue;
                        (float sr, float sg, float sbCol, float sa) = ParseColorWithAlpha(sh.Color);
                        if (sa <= 0f) continue;
                        float baseAlpha = sa * el.Source.Opacity;
                        int steps = sh.BlurRadiusPt > 0.5f ? 3 : 1;
                        for (int step = 0; step < steps; step++)
                        {
                            float expand = sh.SpreadRadiusPt + (steps == 1 ? 0f : sh.BlurRadiusPt * ((float)(step + 1) / steps));
                            float stepAlpha = steps == 1 ? baseAlpha : baseAlpha * (0.45f / steps) * (steps - step);
                            float sx = bx + sh.OffsetXPt - expand;
                            float sy = by - sh.OffsetYPt - expand;
                            float sw = MathF.Max(0.1f, bw + 2f * expand);
                            float shH = MathF.Max(0.1f, bh + 2f * expand);
                            sb.AppendLine("q");
                            if (GsFor(stepAlpha) is { } shGs)
                                sb.AppendLine($"/{shGs} gs");
                            if (TransformFor(el) is { } shRot)
                                AppendCm(sb, shRot);
                            sb.Append(sr.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                            sb.Append(sg.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                            sb.Append(sbCol.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" rg");
                            if (el.Source.BorderRadius > 0f)
                            {
                                float srRad = el.Source.BorderRadius + MathF.Max(0f, expand);
                                SvgPdfEmitter.AppendRoundedRect(sb, sx, sy, sw, shH, srRad, srRad);
                            }
                            else
                            {
                                sb.Append(sx.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                                sb.Append(sy.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                                sb.Append(sw.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                                sb.Append(shH.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" re");
                            }
                            sb.AppendLine("f");
                            sb.AppendLine("Q");
                        }
                    }
                    sb.AppendLine("BT");
                    currentFamily = null;
                    currentSize = 0f;
                }
            }

            // background: linear-gradient → PDF axial shading clipped to the box rect (Phase 14).
            if (el.Source?.BackgroundGradient is { Stops.Count: >= 2 }
                && gradientResNames.TryGetValue(el, out string? shName))
            {
                sb.AppendLine("ET");
                float gx = el.Position.X;
                float gy = pageHeightPt - el.Position.Y - el.Position.Height;
                float gw = el.Position.Width;
                float gh = el.Position.Height;
                sb.AppendLine("q");
                if (GsFor(el.Source.Opacity) is { } gGs)
                    sb.AppendLine($"/{gGs} gs");
                if (TransformFor(el) is { } gRot)
                    AppendCm(sb, gRot);
                if (el.Source.BorderRadius > 0f)
                {
                    SvgPdfEmitter.AppendRoundedRect(sb, gx, gy, gw, gh, el.Source.BorderRadius, el.Source.BorderRadius);
                    sb.AppendLine("W n");
                }
                else
                {
                    sb.Append(gx.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                    sb.Append(gy.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                    sb.Append(gw.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                    sb.Append(gh.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" re W n");
                }
                sb.AppendLine($"/{shName} sh");
                sb.AppendLine("Q");
                sb.AppendLine("BT");
                currentFamily = null;
                currentSize = 0f;
            }

            // background: radial-gradient → PDF radial shading (ShadingType 3) clipped to the box
            // rect (Phase 15). Clip ordering (Pitfall P3): clip re W n FIRST (in page user space),
            // then element transform cm (if any), then ellipse anisotropic cm (if ellipse), then sh.
            if (el.Source?.BackgroundRadialGradient is { Stops.Count: >= 2 }
                && gradientResNames.TryGetValue(el, out string? radShName))
            {
                sb.AppendLine("ET");
                float rx = el.Position.X;
                float ry = pageHeightPt - el.Position.Y - el.Position.Height;
                float rw = el.Position.Width;
                float rh = el.Position.Height;
                sb.AppendLine("q");
                if (GsFor(el.Source.Opacity) is { } radGs)
                    sb.AppendLine($"/{radGs} gs");
                // P3: clip in page user space BEFORE any cm.
                if (el.Source.BorderRadius > 0f)
                {
                    SvgPdfEmitter.AppendRoundedRect(sb, rx, ry, rw, rh, el.Source.BorderRadius, el.Source.BorderRadius);
                    sb.AppendLine("W n");
                }
                else
                {
                    sb.Append(rx.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                    sb.Append(ry.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                    sb.Append(rw.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                    sb.Append(rh.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" re W n");
                }
                // Element affine transform cm (if any).
                if (TransformFor(el) is { } radRot)
                    AppendCm(sb, radRot);
                // Ellipse anisotropic cm — maps unit-circle shading to actual ellipse (ellipse only).
                if (radialEllipseCms.TryGetValue(el, out string? ellipseCm))
                    sb.AppendLine(ellipseCm);
                sb.AppendLine($"/{radShName} sh");
                sb.AppendLine("Q");
                sb.AppendLine("BT");
                currentFamily = null;
                currentSize = 0f;
            }

            // background-color: fill a solid rectangle (or rounded rect when BorderRadius > 0) before any content.
            if (el.Source?.BackgroundGradient is null
                && el.Source?.BackgroundRadialGradient is null
                && el.Source?.BackgroundColor is { Length: > 0 } bgColorVal
                && ParseColorWithAlpha(bgColorVal).A > 0f)
            {
                sb.AppendLine("ET");
                (float bgR, float bgG, float bgB, float bgA) = ParseColorWithAlpha(bgColorVal);
                float effectiveBgAlpha = bgA * el.Source.Opacity;
                float bgX = el.Position.X;
                float bgY = pageHeightPt - el.Position.Y - el.Position.Height;
                float bgW = el.Position.Width;
                float bgH = el.Position.Height;
                sb.Append("q").AppendLine();
                if (GsFor(effectiveBgAlpha) is { } bgGs)
                    sb.AppendLine($"/{bgGs} gs");
                if (TransformFor(el) is { } bgRot)
                    AppendCm(sb, bgRot);
                sb.Append(bgR.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(bgG.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(bgB.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" rg");
                if (el.Source.BorderRadius > 0f)
                {
                    SvgPdfEmitter.AppendRoundedRect(sb, bgX, bgY, bgW, bgH, el.Source.BorderRadius, el.Source.BorderRadius);
                }
                else
                {
                    sb.Append(bgX.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                    sb.Append(bgY.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                    sb.Append(bgW.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                    sb.Append(bgH.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" re");
                }
                sb.AppendLine("f");
                sb.AppendLine("Q");
                sb.AppendLine("BT");
                currentFamily = null;
                currentSize = 0f;
            }

            // Rounded block border stroke when BorderRadius > 0 and borders are declared on a non-table-cell box.
            if (el.Source is { BorderRadius: > 0f } roundedBox
                && el.Source is not TableCellBox
                && (roundedBox.BorderTop > 0f || roundedBox.BorderRight > 0f || roundedBox.BorderBottom > 0f || roundedBox.BorderLeft > 0f)
                && ParseColorWithAlpha(roundedBox.Source?.Style?.GetValue("border-top-color")
                                       ?? roundedBox.Source?.Style?.GetValue("border-color")
                                       ?? "black").A > 0f)
            {
                sb.AppendLine("ET");
                string? bColorCss = roundedBox.Source?.Style?.GetValue("border-top-color")
                                 ?? roundedBox.Source?.Style?.GetValue("border-color")
                                 ?? "black";
                (float brR, float brG, float brB, float brA) = ParseColorWithAlpha(bColorCss);
                float lw = MathF.Max(MathF.Max(roundedBox.BorderTop, roundedBox.BorderBottom),
                                     MathF.Max(roundedBox.BorderLeft, roundedBox.BorderRight));
                float bx = el.Position.X;
                float by = pageHeightPt - el.Position.Y - el.Position.Height;
                float bw = el.Position.Width;
                float bh = el.Position.Height;
                sb.AppendLine("q");
                if (GsFor(brA * roundedBox.Opacity) is { } brGs)
                    sb.AppendLine($"/{brGs} gs");
                if (TransformFor(el) is { } brRot)
                    AppendCm(sb, brRot);
                sb.Append(brR.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(brG.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(brB.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" RG");
                sb.Append(lw.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" w");
                SvgPdfEmitter.AppendRoundedRect(sb, bx, by, bw, bh, roundedBox.BorderRadius, roundedBox.BorderRadius);
                sb.AppendLine("S");
                sb.AppendLine("Q");
                sb.AppendLine("BT");
                currentFamily = null;
                currentSize = 0f;
            }

            // Plain (square-cornered) borders on block-level boxes: each declared side is stroked in
            // its own colour, inset by half its width so the stroke stays inside the border box.
            // Table cells draw their own borders below; inline text runs carry no box border.
            if (el.Source is { BorderRadius: <= 0f } squareBox
                && el.Source is not TableCellBox and not InlineBox
                && (squareBox.BorderTop > 0f || squareBox.BorderRight > 0f
                    || squareBox.BorderBottom > 0f || squareBox.BorderLeft > 0f))
            {
                sb.AppendLine("ET");
                sb.AppendLine("q");
                if (GsFor(squareBox.Opacity) is { } sqGs)
                    sb.AppendLine($"/{sqGs} gs");
                if (TransformFor(el) is { } sqRot)
                    AppendCm(sb, sqRot);
                float left = el.Position.X;
                float right = el.Position.X + el.Position.Width;
                float top = pageHeightPt - el.Position.Y;
                float bottom = pageHeightPt - el.Position.Y - el.Position.Height;
                AppendBorderSide(sb, squareBox, "border-top-style", "border-top-color", squareBox.BorderTop,
                    left, top - squareBox.BorderTop / 2f, right, top - squareBox.BorderTop / 2f);
                AppendBorderSide(sb, squareBox, "border-right-style", "border-right-color", squareBox.BorderRight,
                    right - squareBox.BorderRight / 2f, bottom, right - squareBox.BorderRight / 2f, top);
                AppendBorderSide(sb, squareBox, "border-bottom-style", "border-bottom-color", squareBox.BorderBottom,
                    left, bottom + squareBox.BorderBottom / 2f, right, bottom + squareBox.BorderBottom / 2f);
                AppendBorderSide(sb, squareBox, "border-left-style", "border-left-color", squareBox.BorderLeft,
                    left + squareBox.BorderLeft / 2f, bottom, left + squareBox.BorderLeft / 2f, top);
                sb.AppendLine("Q");
                sb.AppendLine("BT");
                currentFamily = null;
                currentSize = 0f;
            }

            // Inline <svg> vector rendering (pure PDF path operators).
            if (el.Source is SvgBox svgBox)
            {
                sb.AppendLine("ET");
                int svgMcid = -1;
                if (structTree is not null)
                {
                    svgMcid = structTree.RegisterMarkedContent(pageIndex, "Figure", altText: svgBox.AltText ?? (structTree.IsPdfUa2 ? null : "Vector graphic"));
                    sb.Append(PdfStructureTreeBuilder.EndMarkedContent()); // close /Artifact
                    sb.Append(PdfStructureTreeBuilder.BeginMarkedContent("Figure", svgMcid));
                }
                sb.AppendLine("q");
                if (GsFor(svgBox.Opacity) is { } svgGs)
                    sb.AppendLine($"/{svgGs} gs");
                if (TransformFor(el) is { } svgRot)
                    AppendCm(sb, svgRot);
                SvgPdfEmitter.Emit(sb, svgBox, el.Position, pageHeightPt, ParseColorWithAlpha);
                sb.AppendLine("Q");
                if (svgMcid >= 0)
                {
                    sb.Append(PdfStructureTreeBuilder.EndMarkedContent());
                    sb.Append(PdfStructureTreeBuilder.BeginArtifact());
                }
                sb.AppendLine("BT");
                currentFamily = null;
                currentSize = 0f;
                continue;
            }

            // background-image: draw data-URI image as XObject at element bounds
            if (el.Source?.BackgroundImageSrc is { Length: > 0 } bgSrc &&
                srcToResName.TryGetValue(bgSrc, out string? bgImgRes))
            {
                sb.AppendLine("ET");
                BoxNode bgBox = el.Source;
                // background-origin: padding-box; background-clip: border-box (CSS initial values).
                var paddingBox = new Rect(
                    el.Position.X + bgBox.BorderLeft,
                    el.Position.Y + bgBox.BorderTop,
                    el.Position.Width - bgBox.BorderLeft - bgBox.BorderRight,
                    el.Position.Height - bgBox.BorderTop - bgBox.BorderBottom);
                IComputedStyle? bgStyle = bgBox.Source?.Style;
                IReadOnlyList<Rect> tiles = BackgroundImageLayout.Tiles(paddingBox,
                    bgBox.BackgroundImageNaturalWidth, bgBox.BackgroundImageNaturalHeight,
                    bgStyle?.GetValue("background-size"),
                    bgStyle?.GetValue("background-position"),
                    bgStyle?.GetValue("background-repeat"));
                CultureInfo inv = CultureInfo.InvariantCulture;
                sb.AppendLine("q");
                sb.Append(el.Position.X.ToString("F4", inv)).Append(' ')
                  .Append((pageHeightPt - el.Position.Y - el.Position.Height).ToString("F4", inv)).Append(' ')
                  .Append(el.Position.Width.ToString("F4", inv)).Append(' ')
                  .Append(el.Position.Height.ToString("F4", inv)).AppendLine(" re W n");
                foreach (Rect tile in tiles)
                {
                    sb.AppendLine("q");
                    sb.AppendLine($"{tile.Width.ToString("F4", inv)} 0 0 {tile.Height.ToString("F4", inv)} {tile.X.ToString("F4", inv)} {(pageHeightPt - tile.Y - tile.Height).ToString("F4", inv)} cm");
                    sb.AppendLine($"/{bgImgRes} Do");
                    sb.AppendLine("Q");
                }
                sb.AppendLine("Q");
                sb.AppendLine("BT");
                currentFamily = null;
                currentSize = 0f;
            }

            if (el.Source is ReplacedBox replaced)
            {
                // Image — handled outside BT/ET block; close text block temporarily
                // Flush any open BT block to handle image insertion
                sb.AppendLine("ET");

                // Image CTM + Do operator
                if (srcToResName.TryGetValue(replaced.Src ?? "", out string? imgRes))
                {
                    float pdfX = el.Position.X;
                    float pdfY = pageHeightPt - el.Position.Y - el.Position.Height;
                    float w = el.Position.Width;
                    float h = el.Position.Height;

                    int imgMcid = -1;
                    if (structTree is not null)
                    {
                        imgMcid = structTree.RegisterMarkedContent(pageIndex, "Figure", altText: replaced.AltText ?? (structTree.IsPdfUa2 ? null : "Image"));
                        sb.Append(PdfStructureTreeBuilder.EndMarkedContent()); // close /Artifact
                        sb.Append(PdfStructureTreeBuilder.BeginMarkedContent("Figure", imgMcid));
                    }
                    sb.AppendLine("q");
                    if (GsFor(replaced.Opacity) is { } imageGs)
                        sb.AppendLine($"/{imageGs} gs");
                    sb.AppendLine($"{w.ToString("F4", CultureInfo.InvariantCulture)} 0 0 {h.ToString("F4", CultureInfo.InvariantCulture)} {pdfX.ToString("F4", CultureInfo.InvariantCulture)} {pdfY.ToString("F4", CultureInfo.InvariantCulture)} cm");
                    sb.AppendLine($"/{imgRes} Do");
                    sb.AppendLine("Q");
                    if (imgMcid >= 0)
                    {
                        sb.Append(PdfStructureTreeBuilder.EndMarkedContent());
                        sb.Append(PdfStructureTreeBuilder.BeginArtifact());
                    }
                }

                sb.AppendLine("BT");
                currentFamily = null; // force Tf re-emit after image
                currentSize = 0f;
                continue;
            }

            // HrBox: draw a filled rectangle outside BT/ET
            if (el.Source is HrBox hr)
            {
                sb.AppendLine("ET");

                (float hr_r, float hr_g, float hr_b) = ParseHrColor(hr.Color);
                float hr_pdfY = pageHeightPt - el.Position.Y - hr.Thickness / 2f;
                sb.Append(hr_r.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(hr_g.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(hr_b.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" rg");
                sb.Append(el.Position.X.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(hr_pdfY.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(el.Position.Width.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(hr.Thickness.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" re");
                sb.AppendLine("f");

                sb.AppendLine("BT");
                currentFamily = null; // reset font state after re-opening BT
                currentSize = 0f;
                continue;
            }

            // TableCellBox: emit PDF stroke commands for visible border sides (G3 fix).
            // Phase 8.7 Wave 7 added background/border drawing for BlockBox PositionedElements
            // but never extended the path to TableCellBox. 10 of 17 real templates use
            // border-collapse:collapse with explicit 1px solid #008080 cell borders that were
            // silently dropped. This block draws each non-zero border side as a stroked line.
            if (el.Source is TableCellBox tcb)
            {
                bool drawTop    = tcb.BorderTop    > 0f;
                bool drawRight  = tcb.BorderRight  > 0f;
                bool drawBottom = tcb.BorderBottom > 0f;
                bool drawLeft   = tcb.BorderLeft   > 0f;
                if (drawTop || drawRight || drawBottom || drawLeft)
                {
                    sb.AppendLine("ET");

                    // Resolve border color from the source node's computed style.
                    // AngleSharp normalises border shorthand into individual border-*-color properties.
                    string? borderColorCss = tcb.Source?.Style?.GetValue("border-top-color")
                                          ?? tcb.Source?.Style?.GetValue("border-right-color")
                                          ?? tcb.Source?.Style?.GetValue("border-bottom-color")
                                          ?? tcb.Source?.Style?.GetValue("border-left-color")
                                          ?? tcb.Source?.Style?.GetValue("border-color")
                                          ?? "black";
                    if (borderColorCss != lastBorderCss)
                    {
                        lastBorderCss = borderColorCss;
                        lastBorderColor = ParseColorWithAlpha(borderColorCss);
                    }
                    (float cellR, float cellG, float cellB, float cellA) = lastBorderColor;

                    float cellX = el.Position.X;
                    float cellY = el.Position.Y;
                    float cellW = el.Position.Width;
                    float cellH = el.Position.Height;
                    // Y-flip: layout Y=0 at top → PDF Y=0 at bottom
                    float pdfBottom = pageHeightPt - cellY - cellH;
                    float pdfTop    = pageHeightPt - cellY;

                    // Line width: max of all four border sides (corpus = uniform 0.75pt ≈ 1 CSS px)
                    float lw = MathF.Max(MathF.Max(tcb.BorderTop, tcb.BorderBottom),
                                         MathF.Max(tcb.BorderLeft, tcb.BorderRight));
                    if (lw <= 0f) lw = 0.75f;

                    if (cellA > 0f) // transparent/unparseable border colour paints nothing
                    {
                        sb.AppendLine("q");
                        AppendNum(sb, cellR, "F4"); sb.Append((char)32);
                        AppendNum(sb, cellG, "F4"); sb.Append((char)32);
                        AppendNum(sb, cellB, "F4"); sb.AppendLine(" RG");
                        AppendNum(sb, lw, "F4"); sb.AppendLine(" w");
                        AppendCellEdges(sb, cellX, cellX + cellW, pdfTop, pdfBottom,
                            drawTop, drawBottom, drawLeft, drawRight);
                        sb.AppendLine("Q");
                    }
                    sb.AppendLine("BT");
                    currentFamily = null;
                    currentSize = 0f;
                }
                continue; // TableCellBox: no inline text content at this node level
            }

            if (el.Source is not InlineBox inline || string.IsNullOrEmpty(el.ResolvedFontFamily(inline)))
                continue;
            string elementFamily = el.ResolvedFontFamily(inline);

            // Use the per-word text stored by InlineLayoutEngine (Bug A fix).
            // InlineLayoutEngine word-splits each InlineBox and stores the individual word in
            // RenderedText. Falling back to inline.Text would draw the FULL source text (entire
            // line) at every word position, producing overlapping duplicate text.
            string renderText = FontTextShaping.RenderText(el, inline);
            if (string.IsNullOrEmpty(renderText))
                continue;

            // Pure-managed BiDi UAX #9 visual reordering + Arabic contextual shaping (zero-alloc
            // no-op for LTR/Vietnamese). GlyphCollector applies the identical shaping via
            // FontTextShaping, so the subset contains the presentation forms emitted here.
            string visualText = FontTextShaping.Shape(el, inline);

            // Glyph-level shaping (GSUB/GPOS complex text) and CBDT color emoji:
            // identical shaping to glyph collection, so emitted glyph ids are in
            // the subset. Null shapedRun keeps the legacy codepoint Tj path.
            embeddedByFamily.TryGetValue(elementFamily, out EmbeddedFontInfo? embeddedFont);
            faceByFamily.TryGetValue(elementFamily, out TrueTypeFontFace? elementFace);
            ShapedRun? shapedRun = elementFace is not null
                ? FontTextShaping.ShapeGlyphs(el, inline, elementFace)
                : null;
            bool isColorBitmap = embeddedFont is { IsColorBitmapFont: true };

            int textMcid = -1;
            if (structTree is not null)
            {
                string structType = PdfStructureTreeBuilder.MapHtmlTagToStructureType(inline.SemanticTag ?? inline.Source?.LocalName);
                (int groupId, int rowId) = structType is "TH" or "TD" ? CellGroupFor(el) : (-1, -1);
                textMcid = structTree.RegisterMarkedContent(pageIndex, structType, groupId: groupId, rowId: rowId);
                sb.Append(PdfStructureTreeBuilder.EndMarkedContent()); // close /Artifact
                sb.Append(PdfStructureTreeBuilder.BeginMarkedContent(structType, textMcid));
            }

            // Switch font if needed (color-bitmap families have no CID font)
            if (!isColorBitmap &&
                (elementFamily != currentFamily || inline.FontSize != currentSize))
            {
                currentFamily = elementFamily;
                currentSize = inline.FontSize;

                string resName = familyToResName.TryGetValue(currentFamily, out string? rn) ? rn : "F0";
                sb.Append((char)47); sb.Append(resName); sb.Append((char)32);
                AppendNum(sb, currentSize, "F2"); sb.AppendLine(" Tf");
            }

            // Color
            if (inline.Color != lastColorCss)
            {
                lastColorCss = inline.Color;
                lastColor = ParseColor(inline.Color);
            }
            (float r, float g, float b) = lastColor;
            AppendNum(sb, r, "F4"); sb.Append((char)32);
            AppendNum(sb, g, "F4"); sb.Append((char)32);
            AppendNum(sb, b, "F4"); sb.AppendLine(" rg");

            // Synthetic bold: set stroke color = fill color and stroke width scaled to font size.
            // Only applied when font size >= 8pt to avoid noisy artifacts at tiny sizes.
            bool syntheticBold = (el.Bold ?? inline.Bold) && inline.FontSize >= 8f;
            if (syntheticBold)
            {
                // Stroke color equals fill color (RG = stroke counterpart of rg)
                sb.Append(r.ToString("F4", CultureInfo.InvariantCulture));
                sb.Append(' ');
                sb.Append(g.ToString("F4", CultureInfo.InvariantCulture));
                sb.Append(' ');
                sb.Append(b.ToString("F4", CultureInfo.InvariantCulture));
                sb.AppendLine(" RG");

                // Stroke width scaled with font size; clamped to [0.2, 0.8]
                float strokeWidth = MathF.Max(0.2f, MathF.Min(0.8f, (inline.FontSize / 13f) * 0.4f));
                sb.Append(strokeWidth.ToString("F4", CultureInfo.InvariantCulture));
                sb.AppendLine(" w");
            }

            // Absolute positioning via Tm.
            // Synthetic italic: skew the text matrix with c=0.2 (≈11° slant).
            float pdfXt = el.Position.X;
            // Layout positions a run's top at lineBaseline - ascender(run face).
            // The legacy baseline (Y + fontSize) is exact only for the stack-head
            // family; fallback runs (Arabic/CJK/emoji faces have very different
            // ascenders) shift by the ascender difference so mixed-script lines
            // share one baseline. Stack-head text is byte-identical to before.
            float baselineShift = 0f;
            string headFamily = inline.FontFamilies.Count > 0
                ? inline.FontFamilies[0] : inline.FontFamily;
            if (elementFace is not null &&
                !string.Equals(elementFamily, headFamily, StringComparison.OrdinalIgnoreCase) &&
                faceByFamily.TryGetValue(headFamily, out TrueTypeFontFace? headFace) &&
                headFace is not null)
            {
                baselineShift =
                    headFace.Ascender * inline.FontSize / headFace.UnitsPerEm -
                    elementFace.Ascender * inline.FontSize / elementFace.UnitsPerEm;
            }
            float pdfYt = pageHeightPt - el.Position.Y - inline.FontSize + baselineShift;
            if (shapedRun is not null || isColorBitmap)
            {
                // Positioned per glyph group / image below.
            }
            else if (TransformFor(el) is { } tRot)
            {
                // Phase 14: rotate the text about the group pivot. Bake the rotation into Tm — the
                // linear part orients glyphs, and the origin is the rotated text position. (Synthetic
                // italic skew is dropped for rotated runs; watermarks are rarely italic.)
                double ex = tRot.A * pdfXt + tRot.C * pdfYt + tRot.E;
                double fy = tRot.B * pdfXt + tRot.D * pdfYt + tRot.F;
                sb.Append(tRot.A.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(tRot.B.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(tRot.C.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(tRot.D.ToString("F6", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(ex.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(fy.ToString("F4", CultureInfo.InvariantCulture));
                sb.AppendLine(" Tm");
            }
            else
            {
                if (el.Italic ?? inline.Italic)
                {
                    sb.Append("1 0 0.2 1 ");
                }
                else
                {
                    sb.Append("1 0 0 1 ");
                }
                AppendNum(sb, pdfXt, "F4"); sb.Append((char)32);
                AppendNum(sb, pdfYt, "F4"); sb.AppendLine(" Tm");
            }

            // Synthetic bold: switch to fill+stroke rendering mode (Tr=2) before Tj.
            if (syntheticBold && !isColorBitmap)
                sb.AppendLine("2 Tr");

            if (isColorBitmap && embeddedFont is not null && shapedRun is not null)
            {
                EmitColorGlyphs(sb, el, inline, renderText, shapedRun, embeddedFont,
                    colorResByFamilyGid, pdfXt, pdfYt, GsFor, TransformFor);
                currentFamily = null;
                currentSize = 0f;
            }
            else if (shapedRun is not null && embeddedFont is not null)
            {
                // /ActualText carries the logical text: shaped glyph order is
                // visual for Indic reordering / decomposition components, so
                // glyph-by-glyph extraction alone would scramble it. ToUnicode
                // still maps every glyph for viewers that ignore ActualText.
                // RTL runs skip ActualText: extractors apply their own bidi
                // reordering to it and double-reverse the word; ToUnicode plus
                // logical stream order already extract correctly there.
                bool rtlRun = renderText.EnumerateRunes().Any(rune =>
                    rune.Value is >= 0x0590 and <= 0x08FF or >= 0xFB1D and <= 0xFDFF
                        or >= 0xFE70 and <= 0xFEFF);
                if (!rtlRun)
                {
                    sb.Append("1 0 0 1 ");
                    AppendNum(sb, pdfXt, "F4"); sb.Append((char)32);
                    AppendNum(sb, pdfYt, "F4"); sb.AppendLine(" Tm");
                    sb.Append("/Span << /ActualText <FEFF");
                    foreach (char c in renderText)
                        sb.Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    sb.AppendLine("> >> BDC");
                }
                EmitShapedGlyphs(sb, el, inline, shapedRun, embeddedFont,
                    pdfXt, pdfYt, TransformFor);
                if (!rtlRun)
                    sb.AppendLine("EMC");
            }
            else
            {

            // Text as 2-byte GID hex string using CID encoding.
            // Use visualText (BiDi-reordered per-word segment), NOT inline.Text (the full source line).
            // An embedded font whose subset maps none of this text (every glyph missing) still
            // renders: each codepoint emits .notdef and font.missing-glyph warned about it.
            // Only a family with no embedded font at all is a hard failure below.
            if (cpToNewGidMap.TryGetValue(elementFamily, out Dictionary<int, ushort>? cpMap))
            {
                sb.Append('<');
                // Iterate scalar values: an astral character is one glyph, not two surrogates.
                foreach (Rune rune in visualText.EnumerateRunes())
                {
                    if (cpMap.TryGetValue(rune.Value, out ushort newGid))
                        AppendHex4(sb, newGid);
                    else
                        sb.Append("0000"); // .notdef for unmapped glyphs (see font.missing-glyph)
                }
                sb.AppendLine("> Tj");
            }
            else
            {
                // No cpMap at all means no embedded font exists for this family. Under
                // Identity-H encoding, emitting a Latin-1 literal would
                // be interpreted as 2-byte glyph IDs and produce nothing visible (silent blank output).
                // This violates the project's fail-loud rule — throw instead.
                throw new PdfFormatException(
                    "FONT-GID-MAP-MISSING",
                    $"Font GID map missing or empty for family '{elementFamily}'. " +
                    "Ensure the font is declared in @font-face, the font file is resolvable, " +
                    "and the subsetter produced a valid cp→newGid mapping.");
            }
            }

            // Synthetic bold: restore fill-only rendering mode immediately after Tj.
            // Critical — without this reset, subsequent non-bold text would render bold.
            if (syntheticBold && !isColorBitmap)
                sb.AppendLine("0 Tr");

            if (textMcid >= 0)
            {
                sb.Append(PdfStructureTreeBuilder.EndMarkedContent());
                sb.Append(PdfStructureTreeBuilder.BeginArtifact());
            }

            // text-decoration: draw underline or strikethrough outside BT/ET
            if (inline.TextDecoration is "underline" or "line-through")
            {
                float decThickness = inline.FontSize * 0.07f;
                float baselineY = pdfYt; // already in PDF coords (Y=0 at bottom)
                float decY = inline.TextDecoration == "underline"
                    ? baselineY - inline.FontSize * 0.1f
                    : baselineY + inline.FontSize * 0.35f;
                float decX = el.Position.X;
                float decW = el.Position.Width;

                // Capture current font/size for restatement
                string savedFamily = currentFamily ?? "";
                float savedSize = currentSize;

                sb.AppendLine("ET");
                sb.Append("q").AppendLine();
                sb.Append(r.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(g.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(b.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" rg");
                sb.Append(decX.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(decY.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(decW.ToString("F4", CultureInfo.InvariantCulture)); sb.Append(' ');
                sb.Append(decThickness.ToString("F4", CultureInfo.InvariantCulture)); sb.AppendLine(" re");
                sb.AppendLine("f");
                sb.AppendLine("Q");
                sb.AppendLine("BT");

                // Restate font/size after closing and reopening BT
                if (!string.IsNullOrEmpty(savedFamily))
                {
                    string resNameAfterDec = familyToResName.TryGetValue(savedFamily, out string? rnAfterDec) ? rnAfterDec : "F0";
                    sb.Append('/');
                    sb.Append(resNameAfterDec);
                    sb.Append(' ');
                    sb.Append(savedSize.ToString("F2", CultureInfo.InvariantCulture));
                    sb.AppendLine(" Tf");
                }
            }
        }

        sb.AppendLine("ET");
        if (structTree is not null)
            sb.Append(PdfStructureTreeBuilder.EndMarkedContent()); // close /Artifact
        WriteCommands(sb, zlib);
    }

    // ── helper: FlateDecode compression ───────────────────────────────────────

    private static byte[] CompressFlateDecode(byte[] data,
        CompressionLevel level = CompressionLevel.Optimal)
    {
        using var output = new MemoryStream(data.Length / 2 + 64);
        using (var zlib = new ZLibStream(output, level, leaveOpen: true))
            zlib.Write(data, 0, data.Length);
        return output.ToArray();
    }

    // ── helper: font metrics ─────────────────────────────────────────────────

    private static (int UnitsPerEm, int Ascent, int Descent, int CapHeight) ReadFontMetrics(byte[] font)
    {
        int unitsPerEm = 1000;
        int ascent = 800;
        int descent = -200;
        int capHeight = 700;

        if (font.Length < 12) return (unitsPerEm, ascent, descent, capHeight);

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4, 2));
        int headOff = -1, os2Off = -1;

        for (int i = 0; i < numTables; i++)
        {
            int rec = 12 + i * 16;
            if (rec + 16 > font.Length) break;
            string tag = Encoding.ASCII.GetString(font, rec, 4);
            int off = (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(rec + 8, 4));
            if (tag == "head") headOff = off;
            else if (tag == "OS/2") os2Off = off;
        }

        if (headOff >= 0 && headOff + 20 <= font.Length)
            unitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(headOff + 18, 2));

        if (os2Off >= 0 && os2Off + 90 <= font.Length)
        {
            ascent = BinaryPrimitives.ReadInt16BigEndian(font.AsSpan(os2Off + 68, 2));   // sTypoAscender at offset 68
            descent = BinaryPrimitives.ReadInt16BigEndian(font.AsSpan(os2Off + 70, 2));  // sTypoDescender at offset 70
            capHeight = BinaryPrimitives.ReadInt16BigEndian(font.AsSpan(os2Off + 88, 2)); // sCapHeight at offset 88
        }

        return (unitsPerEm, ascent, descent, capHeight);
    }

    // ── helper: gid → advance width ─────────────────────────────────────────

    private static Dictionary<ushort, int> BuildGidToAdvanceMap(byte[] font, int unitsPerEm)
    {
        var map = new Dictionary<ushort, int>();
        if (font.Length < 12) return map;

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4, 2));
        int hmtxOff = -1, hheaOff = -1;
        for (int i = 0; i < numTables; i++)
        {
            int rec = 12 + i * 16;
            if (rec + 16 > font.Length) break;
            string tag = Encoding.ASCII.GetString(font, rec, 4);
            int off = (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(rec + 8, 4));
            if (tag == "hmtx") hmtxOff = off;
            else if (tag == "hhea") hheaOff = off;
        }
        if (hmtxOff < 0 || hheaOff < 0) return map;

        int numberOfHMetrics = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(hheaOff + 34, 2));
        for (int i = 0; i < numberOfHMetrics; i++)
        {
            int off = hmtxOff + i * 4;
            if (off + 2 > font.Length) break;
            ushort rawAdv = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(off, 2));
            int pdfWidth = unitsPerEm > 0 ? (int)Math.Round(rawAdv * 1000.0 / unitsPerEm) : 1000;
            map[(ushort)i] = pdfWidth;
        }
        return map;
    }

    // ── helper: PDF literal string (Latin-1 fallback only) ──────────────────

    private static void AppendPdfStringLatin1(StringBuilder sb, string text)
    {
        foreach (char c in text)
        {
            switch (c)
            {
                case '(': sb.Append("\\("); break;
                case ')': sb.Append("\\)"); break;
                case '\\': sb.Append("\\\\"); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                default:
                    sb.Append(c <= 0xFF ? c : '?');
                    break;
            }
        }
    }

    /// <summary>
    /// Formats a PDF string literal or hex string, supporting UTF-16BE Unicode metadata and
    /// ISO 32000 AES-128/AES-256 string encryption when <paramref name="encryptor"/> is active.
    /// </summary>
    private static string FormatPdfString(string value, IPdfStreamEncryptor? encryptor, int objectId)
    {
        bool hasNonAscii = false;
        foreach (char c in value)
        {
            if (c > 0x7F)
            {
                hasNonAscii = true;
                break;
            }
        }

        if (encryptor is null && !hasNonAscii)
            return $"({EscapePdfString(value)})";

        byte[] raw;
        if (hasNonAscii)
        {
            byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(value);
            raw = new byte[2 + utf16.Length];
            raw[0] = 0xFE;
            raw[1] = 0xFF;
            Buffer.BlockCopy(utf16, 0, raw, 2, utf16.Length);
        }
        else
        {
            raw = Encoding.Latin1.GetBytes(value);
        }

        byte[] finalBytes = encryptor is not null
            ? encryptor.EncryptData(raw, objectId)
            : raw;

        return $"<{Convert.ToHexString(finalBytes)}>";
    }

    /// <summary>Escapes a URI string for use inside a PDF literal string ( ... ).</summary>
    private static string EscapePdfString(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        foreach (char c in value)
        {
            switch (c)
            {
                case '(': sb.Append("\\("); break;
                case ')': sb.Append("\\)"); break;
                case '\\': sb.Append("\\\\"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    // Strokes one border side as a line. Skips zero widths and border-style none/hidden. The
    // colour falls back to the element's `color` (CSS initial value currentColor), then black.
    private static void AppendBorderSide(StringBuilder sb, BoxNode box, string styleProperty, string colorProperty, float width,
        float x1, float y1, float x2, float y2)
    {
        if (width <= 0f) return;
        string? style = box.Source?.Style?.GetValue(styleProperty)?.Trim();
        if (style is "none" or "hidden") return;

        string? color = box.Source?.Style?.GetValue(colorProperty)?.Trim();
        if (string.IsNullOrEmpty(color) || string.Equals(color, "currentcolor", StringComparison.OrdinalIgnoreCase))
            color = box.Source?.Style?.GetValue("color");
        (float r, float g, float b, float a) = ParseColorWithAlpha(string.IsNullOrEmpty(color) ? "black" : color);
        if (a <= 0f) return;

        CultureInfo inv = CultureInfo.InvariantCulture;
        sb.Append(inv, $"{r:F4} {g:F4} {b:F4} RG").AppendLine();
        sb.Append(inv, $"{width:F4} w").AppendLine();
        sb.Append(inv, $"{x1:F4} {y1:F4} m {x2:F4} {y2:F4} l S").AppendLine();
    }

    // ── helper: color ─────────────────────────────────────────────────────────

    /// <summary>
    /// Text-context colour parse: an unparseable value falls back to black
    /// (the initial value of <c>color</c>). Background/border contexts use
    /// <see cref="ParseColorWithAlpha"/>, where unparseable means transparent.
    /// </summary>
    private static (float R, float G, float B) ParseColor(string? cssColor) =>
        TryParseColor(cssColor, out (float R, float G, float B) rgb) ? rgb : (0f, 0f, 0f);

    private static bool TryParseColor(string? cssColor, out (float R, float G, float B) rgb)
    {
        rgb = (0f, 0f, 0f);
        if (string.IsNullOrEmpty(cssColor)) return false;
        string c = cssColor.Trim().ToLowerInvariant();
        (float R, float G, float B)? parsed = c switch
        {
            "black" => (0f, 0f, 0f),
            "white" => (1f, 1f, 1f),
            "red" => (1f, 0f, 0f),
            "green" => (0f, 0.502f, 0f),
            "blue" => (0f, 0f, 1f),
            "gray" or "grey" => (0.502f, 0.502f, 0.502f),
            "yellow" => (1f, 1f, 0f),
            "teal" => (0f, 0.502f, 0.502f),
            "navy" => (0f, 0f, 0.502f),
            "maroon" => (0.502f, 0f, 0f),
            "purple" => (0.502f, 0f, 0.502f),
            "olive" => (0.502f, 0.502f, 0f),
            "silver" => (0.753f, 0.753f, 0.753f),
            "lime" => (0f, 1f, 0f),
            "aqua" or "cyan" => (0f, 1f, 1f),
            "fuchsia" or "magenta" => (1f, 0f, 1f),
            "orange" => (1f, 0.647f, 0f),
            _ when c.Length == 7 && c[0] == '#' => ParseHexColor(c),
            _ when c.Length == 4 && c[0] == '#' => ParseHexColorShort(c),
            _ when c.StartsWith("rgb(", StringComparison.Ordinal) => ParseRgbColor(c),
            _ when c.StartsWith("rgba(", StringComparison.Ordinal) => ParseRgbaColor(c),
            _ => null
        };
        if (parsed is null) return false;
        rgb = parsed.Value;
        return true;
    }

    /// <summary>
    /// Parses CSS 3-char shorthand hex color (#rgb → #rrggbb).
    /// </summary>
    private static (float R, float G, float B)? ParseHexColorShort(string c)
    {
        // #abc → #aabbcc
        if (int.TryParse(c.AsSpan(1, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r) &&
            int.TryParse(c.AsSpan(2, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g) &&
            int.TryParse(c.AsSpan(3, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b))
            return ((r * 17) / 255f, (g * 17) / 255f, (b * 17) / 255f);
        return null;
    }

    /// <summary>
    /// Parses CSS rgb(R, G, B) where components are 0–255 integers.
    /// AngleSharp normalises all color values (including hex) to rgb/rgba format.
    /// </summary>
    private static (float R, float G, float B)? ParseRgbColor(string c)
    {
        // c = "rgb(r, g, b)" (lower-cased, trimmed)
        int open = c.IndexOf('(');
        int close = c.IndexOf(')');
        if (open < 0 || close < 0 || close <= open) return null;
        ReadOnlySpan<char> inner = c.AsSpan(open + 1, close - open - 1);
        Span<Range> parts = stackalloc Range[4];
        int count = inner.Split(parts, ',', StringSplitOptions.TrimEntries);
        if (count < 3) return null;
        if (TryParseColorComponent(inner[parts[0]], out float r) &&
            TryParseColorComponent(inner[parts[1]], out float g) &&
            TryParseColorComponent(inner[parts[2]], out float b))
            return (r, g, b);
        return null;
    }

    /// <summary>
    /// Parses CSS color into (R, G, B, Alpha) with real alpha channel for rgba(...).
    /// Background/border/shadow context: an unparseable colour is transparent,
    /// never opaque black — a value the cascade could not resolve (e.g. an
    /// unsupported colour function) must not paint a black box.
    /// </summary>
    private static (float R, float G, float B, float A) ParseColorWithAlpha(string? cssColor)
    {
        if (string.IsNullOrEmpty(cssColor)) return (0f, 0f, 0f, 0f);
        string c = cssColor.Trim().ToLowerInvariant();
        if (c == "transparent") return (0f, 0f, 0f, 0f);
        if (c.StartsWith("rgba(", StringComparison.Ordinal))
        {
            int open = c.IndexOf('(');
            int close = c.IndexOf(')');
            if (open >= 0 && close > open)
            {
                ReadOnlySpan<char> inner = c.AsSpan(open + 1, close - open - 1);
                Span<Range> parts = stackalloc Range[5];
                int count = inner.Split(parts, ',', StringSplitOptions.TrimEntries);
                if (count >= 4 &&
                    TryParseColorComponent(inner[parts[0]], out float r) &&
                    TryParseColorComponent(inner[parts[1]], out float g) &&
                    TryParseColorComponent(inner[parts[2]], out float b) &&
                    float.TryParse(inner[parts[3]], NumberStyles.Float, CultureInfo.InvariantCulture, out float a))
                {
                    return (r, g, b, Math.Clamp(a, 0f, 1f));
                }
            }
        }
        return TryParseColor(c, out (float R, float G, float B) rgb)
            ? (rgb.R, rgb.G, rgb.B, 1f)
            : (0f, 0f, 0f, 0f);
    }

    /// <summary>
    /// Parses CSS rgba(R, G, B, A) — returns RGB components (use <see cref="ParseColorWithAlpha"/> for alpha).
    /// </summary>
    private static (float R, float G, float B)? ParseRgbaColor(string c)
    {
        // rgba(...) shares the same component layout; reuse rgb parser (alpha ignored in PDF)
        int open = c.IndexOf('(');
        int close = c.IndexOf(')');
        if (open < 0 || close < 0 || close <= open) return null;
        ReadOnlySpan<char> inner = c.AsSpan(open + 1, close - open - 1);
        Span<Range> parts = stackalloc Range[5];
        int count = inner.Split(parts, ',', StringSplitOptions.TrimEntries);
        if (count < 3) return null;
        if (TryParseColorComponent(inner[parts[0]], out float r) &&
            TryParseColorComponent(inner[parts[1]], out float g) &&
            TryParseColorComponent(inner[parts[2]], out float b))
            return (r, g, b);
        return null;
    }

    /// <summary>
    /// Parses a single CSS color component: integer 0–255 → 0.0–1.0f.
    /// </summary>
    private static bool TryParseColorComponent(ReadOnlySpan<char> span, out float value)
    {
        if (float.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out float raw))
        {
            value = raw / 255f;
            return true;
        }
        value = 0f;
        return false;
    }

    /// <summary>
    /// Parses an HR color: accepts "r g b" float triplet (space-separated) or CSS color keyword/hex.
    /// Null → default gray 0.5 0.5 0.5.
    /// </summary>
    private static (float R, float G, float B) ParseHrColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
            return (0.5f, 0.5f, 0.5f);

        // Try "r g b" triplet format first
        string[] parts = color.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 &&
            float.TryParse(parts[0], System.Globalization.NumberStyles.Float, CultureInfo.InvariantCulture, out float r) &&
            float.TryParse(parts[1], System.Globalization.NumberStyles.Float, CultureInfo.InvariantCulture, out float g) &&
            float.TryParse(parts[2], System.Globalization.NumberStyles.Float, CultureInfo.InvariantCulture, out float b))
        {
            return (r, g, b);
        }

        // Fall back to CSS color parsing
        return ParseColor(color);
    }

    private static (float R, float G, float B)? ParseHexColor(string c)
    {
        if (int.TryParse(c.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r) &&
            int.TryParse(c.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g) &&
            int.TryParse(c.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b))
            return (r / 255f, g / 255f, b / 255f);
        return null;
    }

    // ── helper: PDF name sanitization ────────────────────────────────────────

    private static string PdfName(string family)
    {
        var sb = new StringBuilder(family.Length);
        foreach (char c in family)
            sb.Append(char.IsLetterOrDigit(c) || c == '-' ? c : '-');
        return sb.ToString();
    }

    // ── helper: page dimensions ───────────────────────────────────────────────

    private static void WriteCommands(StringBuilder content, ZLibStream zlib)
    {
        Span<byte> buffer = stackalloc byte[4096];
        bool hasCr = false;
        foreach (var c0 in content.GetChunks())
            if (c0.Span.IndexOf((char)13) >= 0) { hasCr = true; break; }
        foreach (var chunk in (hasCr ? content.Replace("\r\n", "\n") : content).GetChunks())
        {
            var remaining = chunk.Span;
            while (!remaining.IsEmpty)
            {
                int take = Math.Min(remaining.Length, buffer.Length);
                int bytes = Encoding.ASCII.GetBytes(remaining[..take], buffer);
                zlib.Write(buffer[..bytes]);
                remaining = remaining[take..];
            }
        }
    }

    private static (float Width, float Height) GetPageDimensions(PdfRenderOptions options)
    {
        (float w, float h) = PdfPageSizeDimensions.Get(options.PageSize);
        return options.Orientation == PdfOrientation.Landscape ? (h, w) : (w, h);
    }

    // ── inner types ───────────────────────────────────────────────────────────

    private sealed record FontObjectIds(
        int Type0Id,
        int CIDFontId,
        int DescriptorId,
        int FontFileId,
        int ToUnicodeId);
}
