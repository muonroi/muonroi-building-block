namespace Muonroi.Pdf.Internal.Writer;

/// <summary>Extra indirect object (font/image/ExtGState) referenced by a signature appearance stream.</summary>
internal sealed record AppearanceExtraObject(int ObjectId, string DictPrefix, byte[]? StreamBytes, bool PreEncoded = false);

/// <summary>
/// A Type0 Liberation Sans font already embedded in the document (e.g. by an
/// earlier signature's appearance), with its ToUnicode codepoint→CID map.
/// Reusing it for covered glyphs avoids re-embedding the same subset on every
/// sequential signature; only glyphs it lacks get a fresh subset.
/// </summary>
internal sealed record ExistingAppearanceFont(
    int Type0Id, bool Bold, IReadOnlyDictionary<int, ushort> CpToGid);

/// <summary>Result of building a visible signature appearance.</summary>
internal sealed record AppearanceBuildResult(
    byte[] ContentStream,
    string FormDictPrefix,
    IReadOnlyList<AppearanceExtraObject> ExtraObjects);

/// <summary>
/// Visible digital-signature appearance (Form XObject) builder with full Unicode:
/// text is rendered with an embedded subset TrueType font (CIDFontType2,
/// Identity-H, ToUnicode) produced by the owned <see cref="TrueTypeFontSubsetter"/>
/// from the bundled Liberation Sans (or caller-supplied TTF), so Vietnamese
/// diacritics are preserved instead of transliterated. Supports custom text
/// lines/colors, a PNG/JPEG stamp image, tick badge with opacity, and the
/// Vietnamese CA-style preset (red text, green tick). Falls back to Type1
/// Helvetica + ASCII transliteration only when no TrueType font is available
/// (slim builds without bundled fonts and no custom font supplied).
/// Size: only weights actually used are embedded, subsets contain only the
/// glyphs of the lines that fit (hinting/name tables stripped), and glyphs
/// already covered by an earlier signature's font are reused by reference.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal static class PdfSignatureAppearanceBuilder
{
    private const float BezierCircleKappa = 0.55228475f;

    private sealed record Line(string Text, float FontSize, (float R, float G, float B) Color, bool Bold,
        PdfSignatureTextAlignment Alignment);

    internal static AppearanceBuildResult Build(
        PdfSignatureAppearance appearance,
        PdfSignatureOptions sigOptions,
        string signerCommonName,
        string signedDateDisplay,
        Func<int> reserveObjectId,
        IReadOnlyList<ExistingAppearanceFont>? existingFonts = null)
    {
        float width = MathF.Max(60f, appearance.Width);
        float height = MathF.Max(28f, appearance.Height);
        bool vietnamese = appearance.Preset == PdfSignatureAppearancePreset.Vietnamese;

        (float R, float G, float B) accent = ParseHexColor(appearance.AccentColor,
            vietnamese ? (0.75f, 0f, 0f) : (12f / 255f, 107f / 255f, 107f / 255f));
        (float R, float G, float B) textColor = appearance.TextColor is not null
            ? ParseHexColor(appearance.TextColor, accent)
            : vietnamese ? accent : (0.18f, 0.20f, 0.24f);
        (float R, float G, float B) tickColor = appearance.TickColor is not null
            ? ParseHexColor(appearance.TickColor, accent)
            : vietnamese ? (0.04f, 0.54f, 0.16f) : accent;
        bool showTick = appearance.ShowTick ?? true;
        float tickOpacity = Math.Clamp(appearance.TickOpacity, 0f, 1f);
        float imageOpacity = Math.Clamp(appearance.ImageOpacity, 0f, 1f);
        bool transparentBg = IsTransparent(appearance.BackgroundColor) || (vietnamese && appearance.BackgroundColor is null);
        bool transparentBorder = IsTransparent(appearance.BorderColor) || (vietnamese && appearance.BorderColor is null);

        List<Line> lines = BuildLines(appearance, sigOptions, signerCommonName, signedDateDisplay,
            vietnamese, accent, textColor, height);

        var extraObjects = new List<AppearanceExtraObject>();
        var resources = new StringBuilder();

        // Layout first: which lines fit (and their truncated text) decides
        // exactly which glyphs the font subsets must contain.
        bool hasImage = appearance.ImageBytes is { Length: > 0 };
        float imageBox = hasImage ? MathF.Min(height - 10f, width * 0.34f) : 0f;
        float badgeRadius = Math.Clamp(height * 0.19f, 6.5f, 12f);
        float textLeft = hasImage ? 6f + imageBox + 7f
            : showTick ? 8f + badgeRadius + 7f + badgeRadius : 8f;
        float textAvail = MathF.Max(20f, width - textLeft - 6f);

        bool useEmbedded = TryGetFaces(appearance,
            out ReadOnlyMemory<byte> regularBytes, out ReadOnlyMemory<byte> boldBytes,
            out string familyName, out bool isCustomFont,
            out TrueTypeFontFace? regularFace, out TrueTypeFontFace? boldFace);

        var displayLines = new List<(Line Line, string Display, float X, float Y)>();
        {
            float totalTextHeight = lines.Sum(l => l.FontSize * 1.35f);
            float y = MathF.Min(height - 6f, (height + totalTextHeight) / 2f);
            foreach (Line line in lines)
            {
                y -= line.FontSize;
                if (y < 2.5f) break;
                string display = line.Text;
                float lineWidth = Measure(display, line, regularFace, boldFace, useEmbedded);
                if (lineWidth > textAvail)
                {
                    display = TruncateToWidth(display, line, textAvail, regularFace, boldFace, useEmbedded);
                    lineWidth = Measure(display, line, regularFace, boldFace, useEmbedded);
                }
                float x = line.Alignment switch
                {
                    PdfSignatureTextAlignment.Center => textLeft + MathF.Max(0f, (textAvail - lineWidth) / 2f),
                    PdfSignatureTextAlignment.Right => textLeft + MathF.Max(0f, textAvail - lineWidth),
                    _ => textLeft
                };
                displayLines.Add((line, display, x, y));
                y -= line.FontSize * 0.35f;
            }
        }

        // Fonts (embedded subset TTF, reused earlier-signature font, or Helvetica).
        FontPlan? regularPlan = null;
        FontPlan? boldPlan = null;
        if (useEmbedded)
        {
            int fontCounter = 0;
            string NextResource() => "F" + (++fontCounter).ToString(CultureInfo.InvariantCulture);
            if (isCustomFont)
            {
                // One face serves both weights: a single subset for the union.
                var allCps = CodepointsOf(displayLines.Select(d => d.Display));
                regularPlan = boldPlan = BuildFontPlan(
                    regularBytes, familyName, allCps, existing: null,
                    reserveObjectId, extraObjects, NextResource);
            }
            else
            {
                var regularCps = CodepointsOf(
                    displayLines.Where(d => !d.Line.Bold).Select(d => d.Display));
                var boldCps = CodepointsOf(
                    displayLines.Where(d => d.Line.Bold).Select(d => d.Display));
                if (regularCps.Count > 0)
                    regularPlan = BuildFontPlan(regularBytes, familyName, regularCps,
                        BestExisting(existingFonts, bold: false, regularCps),
                        reserveObjectId, extraObjects, NextResource);
                if (boldCps.Count > 0)
                    boldPlan = BuildFontPlan(boldBytes, familyName + " Bold", boldCps,
                        BestExisting(existingFonts, bold: true, boldCps),
                        reserveObjectId, extraObjects, NextResource);
            }
            var fontResources = new List<string>();
            foreach (FontPlan? plan in new[] { regularPlan, boldPlan })
            {
                if (plan is null) continue;
                foreach ((string resource, int type0Id, _) in plan.Sources)
                {
                    string entry = $"/{resource} {type0Id} 0 R";
                    if (!fontResources.Contains(entry))
                        fontResources.Add(entry);
                }
            }
            resources.Append("/Font << ").Append(string.Join(" ", fontResources)).Append(" >>");
        }
        else
        {
            resources.Append("/Font << /F1 << /Subtype /Type1 /BaseFont /Helvetica >> ")
                .Append("/F2 << /Subtype /Type1 /BaseFont /Helvetica-Bold >> >>");
        }

        // Optional stamp image.
        int imageId = -1;
        if (appearance.ImageBytes is { Length: > 0 } imageBytes)
        {
            imageId = BuildImageObject(imageBytes, reserveObjectId, extraObjects);
            resources.Append(" /XObject << /Im0 ").Append(imageId).Append(" 0 R >>");
        }

        // Opacity graphics states: only when translucent, shared per opacity,
        // minimal dict (no optional /Type).
        var gstates = new Dictionary<float, string>();
        string? GsFor(float opacity)
        {
            if (opacity >= 0.999f) return null;
            if (!gstates.TryGetValue(opacity, out string? name))
            {
                name = "GS" + gstates.Count.ToString(CultureInfo.InvariantCulture);
                gstates[opacity] = name;
            }
            return name;
        }
        string? tickGs = showTick && !hasImage ? GsFor(tickOpacity) : null;
        string? imageGs = imageId > 0 ? GsFor(imageOpacity) : null;
        if (gstates.Count > 0)
        {
            resources.Append(" /ExtGState << ");
            foreach ((float opacity, string name) in gstates)
                resources.Append('/').Append(name).Append(" << /ca ").Append(Fmt(opacity))
                    .Append(" /CA ").Append(Fmt(opacity)).Append(" >> ");
            resources.Append(">>");
        }

        var sb = new StringBuilder(1024);
        sb.AppendLine("q");

        if (!transparentBg || !transparentBorder)
        {
            (float R, float G, float B) bg = appearance.BackgroundColor is not null && !transparentBg
                ? ParseHexColor(appearance.BackgroundColor, (1f, 1f, 1f))
                : (0.95f + 0.05f * accent.R, 0.95f + 0.05f * accent.G, 0.95f + 0.05f * accent.B);
            (float R, float G, float B) border = appearance.BorderColor is not null && !transparentBorder
                ? ParseHexColor(appearance.BorderColor, accent)
                : accent;
            if (!transparentBg) AppendColor(sb, bg, "rg");
            if (!transparentBorder) AppendColor(sb, border, "RG");
            sb.AppendLine("1 w");
            sb.Append("0.5 0.5 ").Append(Fmt(width - 1f)).Append(' ').Append(Fmt(height - 1f))
                .AppendLine(transparentBg ? " re S" : transparentBorder ? " re f" : " re B");
            if (!vietnamese && !transparentBorder)
            {
                float barWidth = MathF.Min(4.5f, width * 0.04f);
                AppendColor(sb, accent, "rg");
                sb.Append("0.5 0.5 ").Append(Fmt(barWidth)).Append(' ').Append(Fmt(height - 1f)).AppendLine(" re f");
            }
        }

        if (imageId > 0)
        {
            if (imageGs is not null) sb.AppendLine("q /" + imageGs + " gs");
            float imgY = (height - imageBox) / 2f;
            sb.Append(Fmt(imageBox)).Append(" 0 0 ").Append(Fmt(imageBox)).Append(' ')
                .Append(Fmt(6f)).Append(' ').Append(Fmt(imgY)).AppendLine(" cm /Im0 Do");
            if (imageGs is not null) sb.AppendLine("Q");
        }
        else if (showTick)
        {
            float badgeCx = 8f + badgeRadius;
            float badgeCy = height * 0.5f;
            if (tickGs is not null) sb.AppendLine("q /" + tickGs + " gs");
            AppendFilledCircle(sb, badgeCx, badgeCy, badgeRadius, tickColor);
            AppendCheckmark(sb, badgeCx, badgeCy, badgeRadius);
            if (tickGs is not null) sb.AppendLine("Q");
        }

        sb.AppendLine("BT");
        string? currentFont = null;
        float currentSize = -1f;
        foreach ((Line line, string display, float x, float y) in displayLines)
        {
            AppendColor(sb, line.Color, "rg");
            sb.Append("1 0 0 1 ").Append(Fmt(x)).Append(' ').Append(Fmt(y)).AppendLine(" Tm");
            if (useEmbedded && display.Length > 0)
            {
                FontPlan plan = (line.Bold ? boldPlan : regularPlan) ?? regularPlan ?? boldPlan
                    ?? throw new PdfFormatException("SIG-FONT", "Signature appearance font missing.");
                foreach ((string resource, string hex) in plan.EncodeSegments(display))
                {
                    if (resource != currentFont || line.FontSize != currentSize)
                    {
                        sb.Append('/').Append(resource).Append(' ')
                          .Append(Fmt(line.FontSize)).AppendLine(" Tf");
                        currentFont = resource;
                        currentSize = line.FontSize;
                    }
                    sb.Append('<').Append(hex).AppendLine("> Tj");
                }
            }
            else
            {
                string resource = line.Bold ? "F2" : "F1";
                if (resource != currentFont || line.FontSize != currentSize)
                {
                    sb.Append('/').Append(resource).Append(' ')
                      .Append(Fmt(line.FontSize)).AppendLine(" Tf");
                    currentFont = resource;
                    currentSize = line.FontSize;
                }
                sb.Append('(').Append(EscapePdfLiteral(SanitizeToAscii(display))).AppendLine(") Tj");
            }
        }
        sb.AppendLine("ET");
        sb.AppendLine("Q");

        string formDictPrefix =
            $"<< /Type /XObject /Subtype /Form " +
            $"/BBox [0 0 {Fmt(width)} {Fmt(height)}] /Resources << {resources} >>";
        return new AppearanceBuildResult(
            Encoding.ASCII.GetBytes(sb.ToString()), formDictPrefix, extraObjects);
    }

    private static List<Line> BuildLines(
        PdfSignatureAppearance appearance, PdfSignatureOptions sigOptions,
        string signerCommonName, string signedDateDisplay, bool vietnamese,
        (float R, float G, float B) accent, (float R, float G, float B) textColor, float height)
    {
        if (appearance.TextLines is { Count: > 0 } custom)
        {
            return custom.Select(l => new Line(
                l.Text,
                Math.Clamp(l.FontSize, 4f, 72f),
                l.Color is not null ? ParseHexColor(l.Color, textColor) : textColor,
                l.Bold, l.Alignment)).ToList();
        }

        var details = new List<string>();
        if (vietnamese)
        {
            string title = string.IsNullOrWhiteSpace(appearance.Title) || appearance.Title == "Digitally Signed"
                ? "Ký bởi" : appearance.Title;
            if (appearance.ShowSignerName && !string.IsNullOrWhiteSpace(signerCommonName))
                details.Add($"{title}: {signerCommonName}");
            else
                details.Add(title);
            if (appearance.ShowReason && !string.IsNullOrWhiteSpace(sigOptions.Reason))
                details.Add($"Lý do: {sigOptions.Reason}");
            if (appearance.ShowLocation && !string.IsNullOrWhiteSpace(sigOptions.Location))
                details.Add($"Địa điểm: {sigOptions.Location}");
            if (appearance.ShowDate && !string.IsNullOrWhiteSpace(signedDateDisplay))
                details.Add($"Ngày ký: {signedDateDisplay}");
        }
        else
        {
            details.Add(string.IsNullOrWhiteSpace(appearance.Title) ? "Digitally Signed" : appearance.Title);
            if (appearance.ShowSignerName && !string.IsNullOrWhiteSpace(signerCommonName))
                details.Add("By: " + signerCommonName);
            if (appearance.ShowReason && !string.IsNullOrWhiteSpace(sigOptions.Reason))
                details.Add("Reason: " + sigOptions.Reason);
            if (appearance.ShowLocation && !string.IsNullOrWhiteSpace(sigOptions.Location))
                details.Add("Location: " + sigOptions.Location);
            if (appearance.ShowDate && !string.IsNullOrWhiteSpace(signedDateDisplay))
                details.Add("Date: " + signedDateDisplay);
        }

        float usable = MathF.Max(16f, height - 10f);
        float step = MathF.Min(11f, usable / Math.Max(1, details.Count));
        float titleSize = Math.Clamp(step * 0.85f, 6.5f, 9.5f);
        float bodySize = Math.Clamp(step * 0.72f, 5.5f, 7.8f);
        var lines = new List<Line>(details.Count);
        for (int i = 0; i < details.Count; i++)
        {
            bool isTitle = i == 0 && !vietnamese;
            bool isSigner = i == 0 && vietnamese;
            lines.Add(new Line(details[i],
                isTitle ? titleSize : isSigner ? Math.Clamp(bodySize + 0.7f, 6f, 9f) : bodySize,
                isTitle ? accent : textColor,
                isTitle || isSigner,
                PdfSignatureTextAlignment.Left));
        }
        return lines;
    }

    // ── Embedded subset font ─────────────────────────────────────────────────

    /// <summary>
    /// One weight's glyph sources: an optional reused earlier-signature font
    /// plus, for glyphs it lacks, one fresh subset. Encoding switches font
    /// resource per run, so a second signature only embeds its missing glyphs.
    /// </summary>
    private sealed class FontPlan
    {
        public required List<(string Resource, int Type0Id, IReadOnlyDictionary<int, ushort> CpToGid)> Sources { get; init; }

        public IEnumerable<(string Resource, string Hex)> EncodeSegments(string text)
        {
            string? currentResource = null;
            var hex = new StringBuilder();
            foreach (Rune rune in text.EnumerateRunes())
            {
                (string resource, ushort gid) = Lookup(rune.Value);
                if (resource != currentResource && hex.Length > 0 && currentResource is not null)
                {
                    yield return (currentResource, hex.ToString());
                    hex.Clear();
                }
                currentResource = resource;
                hex.Append(gid.ToString("X4", CultureInfo.InvariantCulture));
            }
            if (currentResource is not null && hex.Length > 0)
                yield return (currentResource, hex.ToString());
        }

        private (string Resource, ushort Gid) Lookup(int codepoint)
        {
            foreach ((string resource, _, IReadOnlyDictionary<int, ushort> map) in Sources)
            {
                if (map.TryGetValue(codepoint, out ushort gid))
                    return (resource, gid);
            }
            // Unmapped in the face: .notdef from the last (fresh subset) source.
            return (Sources[^1].Resource, 0);
        }
    }

    private static HashSet<int> CodepointsOf(IEnumerable<string> texts)
    {
        var cps = new HashSet<int>();
        foreach (string text in texts)
            foreach (Rune rune in text.EnumerateRunes())
                cps.Add(rune.Value);
        return cps;
    }

    private static ExistingAppearanceFont? BestExisting(
        IReadOnlyList<ExistingAppearanceFont>? existingFonts, bool bold, HashSet<int> needed)
    {
        if (existingFonts is null) return null;
        ExistingAppearanceFont? best = null;
        int bestCovered = 0;
        foreach (ExistingAppearanceFont candidate in existingFonts)
        {
            if (candidate.Bold != bold) continue;
            int covered = needed.Count(cp => candidate.CpToGid.ContainsKey(cp));
            if (covered > bestCovered)
            {
                best = candidate;
                bestCovered = covered;
            }
        }
        // Reuse only when it saves a meaningful share of the subset.
        return bestCovered >= 3 || (best is not null && bestCovered == needed.Count) ? best : null;
    }

    private static FontPlan BuildFontPlan(
        ReadOnlyMemory<byte> fontBytes, string familyName, HashSet<int> neededCps,
        ExistingAppearanceFont? existing,
        Func<int> reserveObjectId, List<AppearanceExtraObject> extraObjects,
        Func<string> nextResource)
    {
        var sources = new List<(string, int, IReadOnlyDictionary<int, ushort>)>();
        var missing = new HashSet<int>(neededCps);
        if (existing is not null)
        {
            sources.Add((nextResource(), existing.Type0Id, existing.CpToGid));
            missing.RemoveWhere(cp => existing.CpToGid.ContainsKey(cp));
        }
        if (missing.Count > 0 || sources.Count == 0)
        {
            EmbeddedAppearanceFont fresh = BuildOneFont(
                fontBytes, missing.Count > 0 ? missing : neededCps,
                familyName, reserveObjectId, extraObjects);
            sources.Add((nextResource(), fresh.Type0Id, fresh.Subset.CpToNewGid));
        }
        return new FontPlan { Sources = sources };
    }

    private static bool TryGetFaces(
        PdfSignatureAppearance appearance,
        out ReadOnlyMemory<byte> regularBytes, out ReadOnlyMemory<byte> boldBytes,
        out string familyName, out bool isCustomFont,
        out TrueTypeFontFace? regularFace, out TrueTypeFontFace? boldFace)
    {
        regularBytes = default;
        boldBytes = default;
        familyName = string.Empty;
        isCustomFont = false;
        regularFace = null;
        boldFace = null;
        if (appearance.FontBytes is { Length: > 0 } customFont)
        {
            regularBytes = customFont;
            boldBytes = customFont;
            familyName = "CustomSignatureFont";
            isCustomFont = true;
        }
        else if (BundledFonts.TryGetFallback("Liberation Sans", FontWeight.Normal, FontStyle.Normal,
                     out regularBytes, out string canon)
                 && BundledFonts.TryGetFallback("Liberation Sans", FontWeight.Bold, FontStyle.Normal,
                     out boldBytes, out _))
        {
            familyName = canon;
        }
        else
        {
            return false;
        }
        regularFace = TrueTypeFontFace.TryParse(regularBytes);
        boldFace = TrueTypeFontFace.TryParse(boldBytes);
        return regularFace is not null && boldFace is not null;
    }

    private sealed class EmbeddedAppearanceFont
    {
        public required int Type0Id { get; init; }
        public required FontSubsetResult Subset { get; init; }
    }

    private static EmbeddedAppearanceFont BuildOneFont(
        ReadOnlyMemory<byte> fontBytes, HashSet<int> codepoints, string familyName,
        Func<int> reserveObjectId, List<AppearanceExtraObject> extraObjects)
    {
        var subsetter = new TrueTypeFontSubsetter();
        FontSubsetResult subset = subsetter.Subset(fontBytes, codepoints, stripHintingAndName: true);
        TrueTypeFontFace face = TrueTypeFontFace.TryParse(fontBytes)
            ?? throw new PdfFormatException("SIG-FONT", "Signature appearance font could not be parsed.");
        byte[] subsetBytes = subset.SubsetBytes.ToArray();
        string baseFont = "AAAAAA+" + new string(familyName.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());

        int toUnicodeId = reserveObjectId();
        int fontFileId = reserveObjectId();
        int descriptorId = reserveObjectId();
        int cidFontId = reserveObjectId();
        int type0Id = reserveObjectId();

        extraObjects.Add(new AppearanceExtraObject(toUnicodeId, "<<", BuildToUnicodeCMap(subset)));
        extraObjects.Add(new AppearanceExtraObject(fontFileId,
            $"<< /Length1 {subsetBytes.Length}", subsetBytes));

        int unitsPerEm = face.UnitsPerEm > 0 ? face.UnitsPerEm : 1000;
        int ascent = (int)Math.Round(face.Ascender * 1000.0 / unitsPerEm);
        int descent = (int)Math.Round(face.Descender * 1000.0 / unitsPerEm);
        extraObjects.Add(new AppearanceExtraObject(descriptorId,
            $"<< /Type /FontDescriptor /FontName /{baseFont} /Flags 4 " +
            $"/FontBBox [0 {descent} 1000 {ascent}] /ItalicAngle 0 /Ascent {ascent} " +
            $"/Descent {descent} /CapHeight 700 /StemV 80 /FontFile2 {fontFileId} 0 R >>",
            null));

        // Group consecutive CIDs: "1 [278 333 556]" instead of one bracket per glyph.
        var widths = new StringBuilder();
        int prevGid = -2;
        foreach ((int cp, ushort newGid) in subset.CpToNewGid.OrderBy(kv => kv.Value))
        {
            int advance = (int)Math.Round(face.GetCharAdvanceWidth(cp, 1000f));
            if (newGid != prevGid + 1)
            {
                if (prevGid >= 0) widths.Append(']');
                widths.Append(' ').Append(newGid).Append(" [");
            }
            else
            {
                widths.Append(' ');
            }
            widths.Append(advance.ToString(CultureInfo.InvariantCulture));
            prevGid = newGid;
        }
        if (prevGid >= 0) widths.Append(']');
        extraObjects.Add(new AppearanceExtraObject(cidFontId,
            $"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{baseFont} " +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /DW 1000 " +
            $"/W [{widths} ] /FontDescriptor {descriptorId} 0 R /CIDToGIDMap /Identity >>",
            null));
        extraObjects.Add(new AppearanceExtraObject(type0Id,
            $"<< /Type /Font /Subtype /Type0 /BaseFont /{baseFont} /Encoding /Identity-H " +
            $"/DescendantFonts [{cidFontId} 0 R] /ToUnicode {toUnicodeId} 0 R >>",
            null));

        return new EmbeddedAppearanceFont { Type0Id = type0Id, Subset = subset };
    }

    private static byte[] BuildToUnicodeCMap(FontSubsetResult subset)
    {
        var entries = subset.CpToNewGid
            .GroupBy(kv => kv.Value)
            .Select(g => (NewGid: g.Key, Cp: g.Min(kv => kv.Key)))
            .OrderBy(e => e.NewGid)
            .ToList();
        var sb = new StringBuilder();
        sb.Append("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n");
        sb.Append("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n");
        sb.Append("/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n");
        sb.Append("1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
        for (int offset = 0; offset < entries.Count; offset += 100)
        {
            int count = Math.Min(100, entries.Count - offset);
            sb.Append(count).Append(" beginbfchar\n");
            for (int k = 0; k < count; k++)
            {
                (ushort gid, int cp) = entries[offset + k];
                string utf16 = Rune.TryCreate(cp, out Rune rune)
                    ? string.Concat(rune.ToString().Select(c => ((int)c).ToString("X4", CultureInfo.InvariantCulture)))
                    : "FFFD";
                sb.Append('<').Append(gid.ToString("X4", CultureInfo.InvariantCulture))
                    .Append("> <").Append(utf16).Append(">\n");
            }
            sb.Append("endbfchar\n");
        }
        sb.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    // ── Stamp image ──────────────────────────────────────────────────────────

    private static int BuildImageObject(
        byte[] imageBytes, Func<int> reserveObjectId, List<AppearanceExtraObject> extraObjects)
    {
        var decoder = new PureImageDecoder();
        DecodedImage decoded = decoder.Decode(imageBytes,
            imageBytes.Length >= 2 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8
                ? "image/jpeg" : "image/png");
        int imageId = reserveObjectId();
        bool isJpeg = imageBytes.Length >= 2 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8;
        if (isJpeg)
        {
            (int components, bool adobeCmyk) = OwnedPdfWriter.JpegInfo(imageBytes);
            string colorSpace = components switch { 1 => "/DeviceGray", 4 => "/DeviceCMYK", _ => "/DeviceRGB" };
            string decode = components == 4 && adobeCmyk ? " /Decode [1 0 1 0 1 0 1 0]" : "";
            extraObjects.Add(new AppearanceExtraObject(imageId,
                $"<< /Type /XObject /Subtype /Image /Width {decoded.Width} /Height {decoded.Height} " +
                $"/ColorSpace {colorSpace} /BitsPerComponent 8{decode} /Filter /DCTDecode",
                imageBytes, PreEncoded: true));
        }
        else
        {
            (byte[] rawRgb, byte[]? alpha) = OwnedPdfWriter.DecodePngWithAlpha(
                imageBytes, decoded.Width, decoded.Height);
            string smask = "";
            if (alpha is not null)
            {
                int smaskId = reserveObjectId();
                extraObjects.Add(new AppearanceExtraObject(smaskId,
                    $"<< /Type /XObject /Subtype /Image /Width {decoded.Width} /Height {decoded.Height} " +
                    "/ColorSpace /DeviceGray /BitsPerComponent 8",
                    alpha));
                smask = $" /SMask {smaskId} 0 R";
            }
            extraObjects.Add(new AppearanceExtraObject(imageId,
                $"<< /Type /XObject /Subtype /Image /Width {decoded.Width} /Height {decoded.Height} " +
                $"/ColorSpace /DeviceRGB /BitsPerComponent 8{smask}",
                rawRgb));
        }
        return imageId;
    }

    // ── Text measurement ─────────────────────────────────────────────────────

    private static float Measure(string text, Line line,
        TrueTypeFontFace? regular, TrueTypeFontFace? bold, bool useEmbedded)
    {
        if (useEmbedded)
        {
            TrueTypeFontFace? face = line.Bold ? bold : regular;
            if (face is null) return text.Length * line.FontSize * 0.52f;
            float w = 0f;
            foreach (Rune rune in text.EnumerateRunes())
                w += face.GetCharAdvanceWidth(rune.Value, line.FontSize);
            return w;
        }
        return SanitizeToAscii(text).Length * line.FontSize * 0.52f;
    }

    private static string TruncateToWidth(string text, Line line, float maxWidth,
        TrueTypeFontFace? regular, TrueTypeFontFace? bold, bool useEmbedded)
    {
        const string ellipsis = "…";
        var runes = text.EnumerateRunes().ToList();
        while (runes.Count > 0)
        {
            string candidate = string.Concat(runes.Select(r => r.ToString())) + ellipsis;
            if (Measure(candidate, line, regular, bold, useEmbedded) <= maxWidth)
                return candidate;
            runes.RemoveAt(runes.Count - 1);
        }
        return ellipsis;
    }

    // ── Graphics helpers ─────────────────────────────────────────────────────

    private static void AppendColor(StringBuilder sb, (float R, float G, float B) c, string op) =>
        sb.Append(Fmt(c.R)).Append(' ').Append(Fmt(c.G)).Append(' ').Append(Fmt(c.B)).Append(' ').AppendLine(op);

    private static void AppendFilledCircle(StringBuilder sb, float cx, float cy, float r,
        (float R, float G, float B) color)
    {
        float k = r * BezierCircleKappa;
        AppendColor(sb, color, "rg");
        sb.Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy)).AppendLine(" m");
        sb.Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy + k)).Append(' ')
          .Append(Fmt(cx + k)).Append(' ').Append(Fmt(cy + r)).Append(' ')
          .Append(Fmt(cx)).Append(' ').Append(Fmt(cy + r)).AppendLine(" c");
        sb.Append(Fmt(cx - k)).Append(' ').Append(Fmt(cy + r)).Append(' ')
          .Append(Fmt(cx - r)).Append(' ').Append(Fmt(cy + k)).Append(' ')
          .Append(Fmt(cx - r)).Append(' ').Append(Fmt(cy)).AppendLine(" c");
        sb.Append(Fmt(cx - r)).Append(' ').Append(Fmt(cy - k)).Append(' ')
          .Append(Fmt(cx - k)).Append(' ').Append(Fmt(cy - r)).Append(' ')
          .Append(Fmt(cx)).Append(' ').Append(Fmt(cy - r)).AppendLine(" c");
        sb.Append(Fmt(cx + k)).Append(' ').Append(Fmt(cy - r)).Append(' ')
          .Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy - k)).Append(' ')
          .Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy)).AppendLine(" c");
        sb.AppendLine("f");
    }

    private static void AppendCheckmark(StringBuilder sb, float cx, float cy, float r)
    {
        sb.AppendLine("1 1 1 RG");
        sb.Append(Fmt(MathF.Max(1.1f, r * 0.16f))).AppendLine(" w 1 J 1 j");
        sb.Append(Fmt(cx - r * 0.42f)).Append(' ').Append(Fmt(cy - r * 0.02f)).AppendLine(" m");
        sb.Append(Fmt(cx - r * 0.10f)).Append(' ').Append(Fmt(cy - r * 0.34f)).AppendLine(" l");
        sb.Append(Fmt(cx + r * 0.46f)).Append(' ').Append(Fmt(cy + r * 0.34f)).AppendLine(" l");
        sb.AppendLine("S");
    }

    private static bool IsTransparent(string? color) =>
        color is not null && color.Trim().Equals("transparent", StringComparison.OrdinalIgnoreCase);

    internal static (float R, float G, float B) ParseHexColor(
        string? hex, (float R, float G, float B) fallback)
    {
        if (string.IsNullOrWhiteSpace(hex) || IsTransparent(hex))
            return fallback;
        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#')
            span = span[1..];
        if (span.Length == 3 &&
            int.TryParse(span[0..1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r3) &&
            int.TryParse(span[1..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g3) &&
            int.TryParse(span[2..3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b3))
        {
            return ((r3 * 17) / 255f, (g3 * 17) / 255f, (b3 * 17) / 255f);
        }
        if (span.Length == 6 &&
            int.TryParse(span[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r6) &&
            int.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g6) &&
            int.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b6))
        {
            return (r6 / 255f, g6 / 255f, b6 / 255f);
        }
        return fallback;
    }

    /// <summary>Transliterates to printable ASCII (Helvetica fallback path only).</summary>
    internal static string SanitizeToAscii(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;
        string decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            char mapped = c switch
            {
                'Đ' => 'D',
                'đ' => 'd',
                '–' or '—' => '-',
                '‘' or '’' => '\'',
                '“' or '”' => '"',
                ' ' => ' ',
                _ => c
            };
            if (mapped >= 0x20 && mapped <= 0x7E)
                sb.Append(mapped);
            else if (mapped is '\r' or '\n' or '\t')
                sb.Append(' ');
        }
        return sb.ToString().Trim();
    }

    private static string EscapePdfLiteral(string text)
    {
        var sb = new StringBuilder(text.Length + 4);
        foreach (char c in text)
        {
            if (c == '\\' || c == '(' || c == ')')
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Fmt(float value)
    {
        string text = value.ToString("F2", CultureInfo.InvariantCulture);
        if (text.Contains('.'))
            text = text.TrimEnd('0').TrimEnd('.');
        return text is "-0" or "" ? "0" : text;
    }
}
