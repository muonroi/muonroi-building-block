using System.Text.RegularExpressions;
using Muonroi.Pdf.Abstractions.Manipulation;
using Muonroi.Pdf.Manipulation;

namespace Muonroi.Pdf;

/// <summary>
/// Structural conformance validator for PDF/A (ISO 19005-2/-3/-4), PDF/UA
/// (ISO 14289-1/-2) and PDF/X-4 (ISO 15930-7) profiles.
/// </summary>
/// <remarks>
/// <para>
/// This is a fast, pure-managed, in-process gate: header version, XMP
/// identification (<c>pdfaid</c>/<c>pdfuaid</c>/<c>pdfxid</c>), output intent,
/// encryption, embedded-file rules, <c>/Info</c> restrictions, embedded fonts,
/// tagged structure (namespace, figure alternative text, table headers),
/// document language/title and page boxes are checked against the selected
/// profile, returning typed <see cref="PdfValidationIssue"/> findings with
/// stable rule codes.
/// </para>
/// <para>
/// It is deliberately <b>not</b> a full ISO validator: content-stream operator
/// rules, colour-space usage, font-program validity and the complete
/// ISO/TS 32005 structure inclusion matrix are out of scope. Use veraPDF for
/// authoritative conformance determination; use this validator in CI /
/// request paths to catch profile regressions before archival or exchange.
/// </para>
/// <para><see cref="Validate"/> never throws for malformed input — parse
/// failures are reported as error issues.</para>
/// </remarks>
public static class PdfValidator
{
    /// <summary>Validates <paramref name="pdf"/> structurally against <paramref name="profile"/>.</summary>
    public static PdfValidationReport Validate(byte[]? pdf, PdfValidationProfile profile)
    {
        var issues = new List<PdfValidationIssue>();
        string prefix = Prefix(profile);

        if (pdf is null || pdf.Length == 0)
        {
            issues.Add(Error("PDF-EMPTY", "Input is null or empty; not a PDF document."));
            return Report(profile, issues, null, 0);
        }

        string? version = ReadHeaderVersion(pdf);
        if (version is null)
            issues.Add(Error("PDF-HEADER", "No %PDF-x.y header found in the first 1024 bytes."));
        if (!Encoding.Latin1.GetString(pdf.AsSpan(Math.Max(0, pdf.Length - 2048))).Contains("%%EOF", StringComparison.Ordinal))
            issues.Add(Warning("PDF-EOF", "No %%EOF marker in the last 2048 bytes (truncated file or trailing garbage)."));

        PdfDocumentReader reader;
        try
        {
            reader = PdfDocumentReader.Open(pdf, new PdfManipulationLimits());
        }
        catch (PdfException ex)
        {
            if (ex.RuleId.StartsWith("manipulation.encrypted", StringComparison.Ordinal)
                || ex.RuleId.StartsWith("manipulation.wrong-password", StringComparison.Ordinal)
                || ex.RuleId.StartsWith("manipulation.unsupported-security-handler", StringComparison.Ordinal))
            {
                issues.Add(Error($"{prefix}-ENCRYPTED",
                    $"Document is encrypted and cannot be opened without a password; {ProfileName(profile)} forbids encryption/access restrictions. ({ex.RuleId})"));
            }
            else
            {
                issues.Add(Error("PDF-PARSE", $"Document could not be parsed: [{ex.RuleId}] {ex.Message}"));
            }
            return Report(profile, issues, version, 0);
        }

        var ctx = new Context(reader, profile, prefix, issues);
        try
        {
            ctx.Run(version);
        }
        catch (PdfException ex)
        {
            issues.Add(Error("PDF-PARSE", $"Structural check aborted: [{ex.RuleId}] {ex.Message}"));
        }

        return Report(profile, issues, version, reader.Pages.Count);
    }

    private static PdfValidationReport Report(
        PdfValidationProfile profile, List<PdfValidationIssue> issues, string? version, int pageCount) =>
        new() { Profile = profile, Issues = issues, PdfVersion = version, PageCount = pageCount };

    private static string Prefix(PdfValidationProfile profile) => profile switch
    {
        PdfValidationProfile.PdfA2b => "PDFA2B",
        PdfValidationProfile.PdfA3b => "PDFA3B",
        PdfValidationProfile.PdfA3u => "PDFA3U",
        PdfValidationProfile.PdfA4 => "PDFA4",
        PdfValidationProfile.PdfA4e => "PDFA4E",
        PdfValidationProfile.PdfA4f => "PDFA4F",
        PdfValidationProfile.PdfUa1 => "PDFUA1",
        PdfValidationProfile.PdfUa2 => "PDFUA2",
        PdfValidationProfile.PdfX4 => "PDFX4",
        _ => "PDF"
    };

    private static string ProfileName(PdfValidationProfile profile) => profile switch
    {
        PdfValidationProfile.PdfA2b => "PDF/A-2b",
        PdfValidationProfile.PdfA3b => "PDF/A-3b",
        PdfValidationProfile.PdfA3u => "PDF/A-3u",
        PdfValidationProfile.PdfA4 => "PDF/A-4",
        PdfValidationProfile.PdfA4e => "PDF/A-4e",
        PdfValidationProfile.PdfA4f => "PDF/A-4f",
        PdfValidationProfile.PdfUa1 => "PDF/UA-1",
        PdfValidationProfile.PdfUa2 => "PDF/UA-2",
        PdfValidationProfile.PdfX4 => "PDF/X-4",
        _ => profile.ToString()
    };

    private static string? ReadHeaderVersion(byte[] pdf)
    {
        string head = Encoding.Latin1.GetString(pdf.AsSpan(0, Math.Min(1024, pdf.Length)));
        Match m = Regex.Match(head, @"%PDF-(\d+\.\d+)");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static PdfValidationIssue Error(string code, string message) =>
        new(code, PdfValidationSeverity.Error, message);

    private static PdfValidationIssue Warning(string code, string message) =>
        new(code, PdfValidationSeverity.Warning, message);

    private sealed class Context(
        PdfDocumentReader reader,
        PdfValidationProfile profile,
        string prefix,
        List<PdfValidationIssue> issues)
    {
        private bool IsPdfA => profile is PdfValidationProfile.PdfA2b or PdfValidationProfile.PdfA3b
            or PdfValidationProfile.PdfA3u or PdfValidationProfile.PdfA4
            or PdfValidationProfile.PdfA4e or PdfValidationProfile.PdfA4f;
        private bool IsPdfA4 => profile is PdfValidationProfile.PdfA4
            or PdfValidationProfile.PdfA4e or PdfValidationProfile.PdfA4f;
        private bool IsUa => profile is PdfValidationProfile.PdfUa1 or PdfValidationProfile.PdfUa2;
        private bool IsUa2 => profile == PdfValidationProfile.PdfUa2;
        private bool IsPdfX => profile == PdfValidationProfile.PdfX4;
        private string Name => ProfileName(profile);

        private void Err(string suffix, string message) => issues.Add(Error($"{prefix}-{suffix}", message));
        private void Warn(string suffix, string message) => issues.Add(Warning($"{prefix}-{suffix}", message));

        internal void Run(string? headerVersion)
        {
            PdfDict catalog = reader.Catalog;
            string? catalogVersion = catalog.GetName("Version");
            string? effectiveVersion = catalogVersion ?? headerVersion;

            CheckVersion(effectiveVersion);
            if (reader.IsEncrypted)
            {
                if (IsUa)
                    Warn("ENCRYPTED", "Document is encrypted; PDF/UA requires content to remain extractable for assistive technology.");
                else
                    Err("ENCRYPTED", $"{Name} forbids encryption, but the trailer carries an /Encrypt dictionary.");
            }

            string? xmp = ReadXmp(catalog);
            CheckIdentification(xmp);
            CheckInfo(catalog, xmp);
            if (IsPdfA || IsPdfX)
                CheckOutputIntent(catalog);
            CheckActions(catalog);
            CheckEmbeddedFiles(catalog);
            CheckFonts();
            if (IsUa)
                CheckTaggedStructure(catalog, xmp);
            if (IsPdfX)
                CheckPageBoxes();
            if (reader.Pages.Count == 0)
                Err("NO-PAGES", "Page tree contains no pages.");
        }

        private void CheckVersion(string? version)
        {
            string? expected = profile switch
            {
                PdfValidationProfile.PdfA2b or PdfValidationProfile.PdfA3b or PdfValidationProfile.PdfA3u => "1.7",
                PdfValidationProfile.PdfA4 or PdfValidationProfile.PdfA4e or PdfValidationProfile.PdfA4f
                    or PdfValidationProfile.PdfUa2 => "2.0",
                PdfValidationProfile.PdfX4 => "1.6",
                _ => null
            };
            if (expected is not null && version != expected)
                Err("VERSION", $"{Name} requires PDF {expected}, but the document declares PDF {version ?? "(unknown)"}.");
            if (profile == PdfValidationProfile.PdfUa1 && version is not null && version != "1.7")
                Warn("VERSION", $"PDF/UA-1 is based on PDF 1.7, but the document declares PDF {version}.");
        }

        private string? ReadXmp(PdfDict catalog)
        {
            if (catalog.Get("Metadata") is not { } metadataValue)
            {
                Err("XMP-MISSING", $"{Name} requires an XMP metadata stream (catalog /Metadata).");
                return null;
            }
            if (reader.Resolve(metadataValue) is not PdfStream stream)
            {
                Err("XMP-MISSING", "Catalog /Metadata does not resolve to a stream.");
                return null;
            }
            if (stream.Dict.GetName("Type") != "Metadata" || stream.Dict.GetName("Subtype") != "XML")
                Warn("XMP-TYPE", "Metadata stream should declare /Type /Metadata /Subtype /XML.");
            if (IsPdfA && stream.Dict.Get("Filter") is not null)
                Err("XMP-FILTER", "PDF/A requires the XMP metadata stream to be uncompressed (no /Filter).");
            try
            {
                return Encoding.UTF8.GetString(reader.DecodeStream(stream));
            }
            catch (PdfException ex)
            {
                Err("XMP-DECODE", $"XMP metadata stream could not be decoded: [{ex.RuleId}] {ex.Message}");
                return null;
            }
        }

        private static string? XmpValue(string? xmp, string property)
        {
            if (xmp is null) return null;
            Match element = Regex.Match(xmp, $@"<{Regex.Escape(property)}>\s*([^<]*?)\s*</{Regex.Escape(property)}>");
            if (element.Success) return element.Groups[1].Value;
            Match attribute = Regex.Match(xmp, $@"{Regex.Escape(property)}\s*=\s*[""']([^""']*)[""']");
            return attribute.Success ? attribute.Groups[1].Value : null;
        }

        private void CheckIdentification(string? xmp)
        {
            if (xmp is null) return;

            if (IsPdfA)
            {
                (string part, string? level, string? rev) = profile switch
                {
                    PdfValidationProfile.PdfA2b => ("2", "B", null),
                    PdfValidationProfile.PdfA3b => ("3", "B", null),
                    PdfValidationProfile.PdfA3u => ("3", "U", null),
                    PdfValidationProfile.PdfA4 => ("4", null, "2020"),
                    PdfValidationProfile.PdfA4e => ("4", "E", "2020"),
                    _ => ("4", "F", "2020")
                };
                string? actualPart = XmpValue(xmp, "pdfaid:part");
                if (actualPart != part)
                    Err("XMP-PART", $"{Name} requires pdfaid:part={part}, found {(actualPart is null ? "(missing)" : $"'{actualPart}'")}.");
                string? actualRev = XmpValue(xmp, "pdfaid:rev");
                if (rev is not null && actualRev != rev)
                    Err("XMP-REV", $"{Name} requires pdfaid:rev={rev}, found {(actualRev is null ? "(missing)" : $"'{actualRev}'")}.");
                string? actualLevel = XmpValue(xmp, "pdfaid:conformance");
                if (level is null && actualLevel is not null)
                    Err("XMP-CONFORMANCE",
                        $"Base PDF/A-4 must not carry pdfaid:conformance (ISO 19005-4 §6.7.3), found '{actualLevel}'.");
                else if (level is not null && actualLevel != level)
                    Err("XMP-CONFORMANCE",
                        $"{Name} requires pdfaid:conformance={level}, found {(actualLevel is null ? "(missing)" : $"'{actualLevel}'")}.");
            }

            if (IsUa)
            {
                string part = IsUa2 ? "2" : "1";
                string? actualPart = XmpValue(xmp, "pdfuaid:part");
                if (actualPart != part)
                    Err("XMP-PART", $"{Name} requires pdfuaid:part={part}, found {(actualPart is null ? "(missing)" : $"'{actualPart}'")}.");
                if (IsUa2)
                {
                    string? rev = XmpValue(xmp, "pdfuaid:rev");
                    if (rev != "2024")
                        Err("XMP-REV", $"PDF/UA-2 requires pdfuaid:rev=2024, found {(rev is null ? "(missing)" : $"'{rev}'")}.");
                }
            }

            if (IsPdfX)
            {
                string? gts = XmpValue(xmp, "pdfxid:GTS_PDFXVersion");
                if (gts != "PDF/X-4:2010")
                    Err("XMP-VERSION",
                        $"PDF/X-4 requires pdfxid:GTS_PDFXVersion='PDF/X-4:2010', found {(gts is null ? "(missing)" : $"'{gts}'")}.");
                if (!xmp.Contains("pdfaExtension:schemas", StringComparison.Ordinal))
                    Warn("XMP-EXTENSION-SCHEMA",
                        "The pdfxid custom XMP schema should be described via pdfaExtension:schemas.");
            }

            if (IsUa || IsPdfX)
            {
                Match title = Regex.Match(xmp, @"<dc:title>.*?<rdf:li[^>]*>([^<]*)</rdf:li>",
                    RegexOptions.Singleline);
                if (!title.Success || string.IsNullOrWhiteSpace(title.Groups[1].Value))
                    Err("TITLE", $"{Name} requires a non-empty XMP dc:title.");
            }
        }

        private void CheckInfo(PdfDict catalog, string? xmp)
        {
            PdfDict? info = reader.Info;
            if (IsPdfA4 && info is not null && catalog.Get("PieceInfo") is null)
            {
                Err("INFO-PRESENT",
                    "PDF/A-4 forbids the trailer /Info key unless the catalog has /PieceInfo (ISO 19005-4 §6.1.3); title/author belong in XMP only.");
            }
            if (IsPdfX)
            {
                string? gts = info?.Get("GTS_PDFXVersion") is PdfString s
                    ? PdfDocumentReader.DecodePdfTextString(s.Bytes) : null;
                if (gts != "PDF/X-4:2010")
                    Err("INFO-GTS-VERSION",
                        $"PDF/X-4 requires /GTS_PDFXVersion (PDF/X-4:2010) in the Info dictionary matching XMP, found {(gts is null ? "(missing)" : $"'{gts}'")}.");
                string? trapped = info?.GetName("Trapped");
                if (trapped is not ("True" or "False" or "Unknown"))
                    Err("INFO-TRAPPED", "PDF/X-4 requires /Trapped (/True, /False or /Unknown) in the Info dictionary.");
            }
            _ = catalog; _ = xmp;
        }

        private void CheckOutputIntent(PdfDict catalog)
        {
            string expectedSubtype = IsPdfX ? "GTS_PDFX" : "GTS_PDFA1";
            if (reader.Resolve(catalog.Get("OutputIntents") ?? new PdfNull()) is not PdfArray intents
                || intents.Items.Count == 0)
            {
                Err("OUTPUT-INTENT", $"{Name} requires a catalog /OutputIntents array with /S /{expectedSubtype}.");
                return;
            }
            bool found = false;
            foreach (PdfValue item in intents.Items)
            {
                if (reader.Resolve(item) is not PdfDict intent) continue;
                if (intent.GetName("S") != expectedSubtype) continue;
                found = true;
                if (intent.Get("OutputConditionIdentifier") is null)
                    Err("OUTPUT-INTENT-CONDITION", "Output intent lacks /OutputConditionIdentifier.");
                if (intent.Get("DestOutputProfile") is not { } profileValue
                    || reader.Resolve(profileValue) is not PdfStream)
                    Err("OUTPUT-INTENT-PROFILE", "Output intent lacks an embedded /DestOutputProfile ICC stream.");
            }
            if (!found)
                Err("OUTPUT-INTENT", $"No output intent with /S /{expectedSubtype} found.");
            if (IsPdfX && intents.Items.Count > 1)
                Warn("OUTPUT-INTENT-COUNT", "PDF/X-4 expects exactly one GTS_PDFX output intent.");
        }

        private void CheckActions(PdfDict catalog)
        {
            bool hasOpenAction = catalog.Get("OpenAction") is not null || catalog.Get("AA") is not null;
            bool hasJavaScript = reader.Resolve(catalog.Get("Names") ?? new PdfNull()) is PdfDict names
                && names.Get("JavaScript") is not null;
            if (!hasOpenAction && !hasJavaScript) return;
            string what = hasJavaScript ? "JavaScript name tree" : "OpenAction/AA";
            if (IsUa)
                Warn("ACTION", $"Catalog carries {what}; ensure it does not interfere with assistive technology.");
            else
                Err("ACTION", $"{Name} forbids document-level actions/JavaScript; catalog carries {what}.");
        }

        private void CheckEmbeddedFiles(PdfDict catalog)
        {
            var fileSpecs = new List<PdfDict>();
            if (reader.Resolve(catalog.Get("AF") ?? new PdfNull()) is PdfArray af)
            {
                foreach (PdfValue item in af.Items)
                    if (reader.Resolve(item) is PdfDict spec) fileSpecs.Add(spec);
            }
            bool hasNameTree = reader.Resolve(catalog.Get("Names") ?? new PdfNull()) is PdfDict names
                && names.Get("EmbeddedFiles") is not null;

            if (fileSpecs.Count == 0 && !hasNameTree) return;

            if (IsPdfX)
            {
                Err("EMBEDDED-FILE", "PDF/X-4 does not permit embedded files.");
                return;
            }
            if (!hasNameTree)
                Err("EMBEDDED-FILE-NAMETREE", "Embedded files must be registered in the /EmbeddedFiles name tree.");
            if (fileSpecs.Count == 0)
                Warn("EMBEDDED-FILE-AF", "EmbeddedFiles name tree present but catalog /AF array is empty/missing.");

            foreach (PdfDict spec in fileSpecs)
            {
                string fileName = spec.Get("UF") is PdfString uf
                    ? PdfDocumentReader.DecodePdfTextString(uf.Bytes)
                    : spec.Get("F") is PdfString f ? PdfDocumentReader.DecodePdfTextString(f.Bytes) : "(unnamed)";
                if (spec.Get("F") is null || spec.Get("UF") is null)
                    Err("EMBEDDED-FILE-NAME", $"Embedded file '{fileName}' lacks /F or /UF in its file specification.");
                if (spec.Get("Desc") is null)
                    Warn("EMBEDDED-FILE-DESC", $"Embedded file '{fileName}' has no /Desc description.");
                if ((IsPdfA || IsUa) && spec.GetName("AFRelationship") is null)
                    Err("EMBEDDED-FILE-RELATIONSHIP", $"Embedded file '{fileName}' lacks /AFRelationship.");

                byte[]? data = EmbeddedFileBytes(spec);
                if (data is null) continue;

                switch (profile)
                {
                    case PdfValidationProfile.PdfA2b:
                        if (!IsPdfADocument(data, "1", "2"))
                            Err("EMBEDDED-FILE-CONFORMANCE",
                                $"PDF/A-2b only permits PDF/A-1/-2 embedded files; '{fileName}' is not.");
                        break;
                    case PdfValidationProfile.PdfA4:
                    case PdfValidationProfile.PdfA4e:
                        if (!IsPdfADocument(data, "4"))
                            Err("EMBEDDED-FILE-CONFORMANCE",
                                $"{Name} only permits PDF/A-4 embedded files; '{fileName}' is not. Use PDF/A-4f for arbitrary files.");
                        break;
                }
            }
        }

        private byte[]? EmbeddedFileBytes(PdfDict spec)
        {
            if (reader.Resolve(spec.Get("EF") ?? new PdfNull()) is not PdfDict ef) return null;
            PdfValue? streamValue = ef.Get("UF") ?? ef.Get("F");
            if (streamValue is null || reader.Resolve(streamValue) is not PdfStream stream) return null;
            try { return reader.DecodeStream(stream); }
            catch (PdfException) { return null; }
        }

        private static bool IsPdfADocument(byte[] data, params string[] parts)
        {
            if (data.Length < 8 || !data.AsSpan(0, 5).SequenceEqual("%PDF-"u8)) return false;
            string text = Encoding.Latin1.GetString(data);
            return parts.Any(part =>
                text.Contains($"<pdfaid:part>{part}</pdfaid:part>", StringComparison.Ordinal)
                || text.Contains($"pdfaid:part=\"{part}\"", StringComparison.Ordinal)
                || text.Contains($"pdfaid:part='{part}'", StringComparison.Ordinal));
        }

        private void CheckFonts()
        {
            var seen = new HashSet<int>();
            foreach (PdfPageNode page in reader.Pages)
            {
                PdfValue? resources = page.Dict.Get("Resources") ?? page.InheritedResources;
                if (reader.Resolve(resources ?? new PdfNull()) is not PdfDict res) continue;
                if (reader.Resolve(res.Get("Font") ?? new PdfNull()) is not PdfDict fonts) continue;
                foreach ((string _, PdfValue fontValue) in fonts.Entries)
                {
                    if (fontValue is PdfRef fontRef && !seen.Add(fontRef.Number)) continue;
                    if (reader.Resolve(fontValue) is PdfDict font)
                        CheckFont(font);
                }
            }
        }

        private void CheckFont(PdfDict font)
        {
            string subtype = font.GetName("Subtype") ?? "(unknown)";
            string baseFont = font.GetName("BaseFont") ?? "(unnamed)";
            if (subtype == "Type3") return; // glyphs are content streams, always embedded

            PdfDict? descriptor = reader.Resolve(font.Get("FontDescriptor") ?? new PdfNull()) as PdfDict;
            if (descriptor is null
                && reader.Resolve(font.Get("DescendantFonts") ?? new PdfNull()) is PdfArray descendants
                && descendants.Items.Count > 0
                && reader.Resolve(descendants.Items[0]) is PdfDict descendant)
            {
                descriptor = reader.Resolve(descendant.Get("FontDescriptor") ?? new PdfNull()) as PdfDict;
            }

            bool embedded = descriptor is not null
                && (descriptor.Get("FontFile") is not null
                    || descriptor.Get("FontFile2") is not null
                    || descriptor.Get("FontFile3") is not null);
            if (!embedded && (IsPdfA || IsPdfX))
                Err("FONT-NOT-EMBEDDED", $"{Name} requires all fonts embedded; /{baseFont} ({subtype}) has no embedded font program.");
            else if (!embedded && IsUa)
                Warn("FONT-NOT-EMBEDDED", $"Font /{baseFont} ({subtype}) is not embedded.");

            if (font.Get("ToUnicode") is null && subtype is "Type0" or "CIDFontType0" or "CIDFontType2")
            {
                if (profile == PdfValidationProfile.PdfA3u)
                    Err("FONT-TOUNICODE", $"PDF/A-3u requires /ToUnicode for all text; /{baseFont} lacks it.");
                else if (IsUa)
                    Warn("FONT-TOUNICODE", $"Font /{baseFont} lacks /ToUnicode; text extraction for assistive technology may fail.");
            }
        }

        private void CheckTaggedStructure(PdfDict catalog, string? xmp)
        {
            string? lang = catalog.Get("Lang") is PdfString langString
                ? PdfDocumentReader.DecodePdfTextString(langString.Bytes) : null;
            if (string.IsNullOrWhiteSpace(lang))
                Err("LANG", $"{Name} requires the document language (catalog /Lang, BCP 47).");

            if (reader.Resolve(catalog.Get("MarkInfo") ?? new PdfNull()) is not PdfDict markInfo
                || markInfo.Get("Marked") is not PdfBool { Value: true })
                Err("MARKINFO", $"{Name} requires /MarkInfo << /Marked true >>.");

            {
                bool displayTitle = reader.Resolve(catalog.Get("ViewerPreferences") ?? new PdfNull()) is PdfDict vp
                    && vp.Get("DisplayDocTitle") is PdfBool { Value: true };
                if (!displayTitle)
                    Err("DISPLAY-DOC-TITLE", $"{Name} requires /ViewerPreferences << /DisplayDocTitle true >>.");
            }

            if (reader.Resolve(catalog.Get("StructTreeRoot") ?? new PdfNull()) is not PdfDict root)
            {
                Err("STRUCT-TREE", $"{Name} requires a /StructTreeRoot structure hierarchy.");
                return;
            }

            var elements = new List<PdfDict>();
            var visited = new HashSet<int>();
            void Walk(PdfValue? value, int depth)
            {
                if (value is null || depth > 64) return;
                if (value is PdfRef r && !visited.Add(r.Number)) return;
                PdfValue resolved = reader.Resolve(value);
                if (resolved is PdfArray array)
                {
                    foreach (PdfValue item in array.Items) Walk(item, depth + 1);
                    return;
                }
                if (resolved is not PdfDict dict) return;
                if (dict.GetName("Type") == "StructElem" || dict.Get("S") is not null)
                    elements.Add(dict);
                Walk(dict.Get("K"), depth + 1);
            }
            Walk(root.Get("K"), 0);

            if (elements.Count == 0)
            {
                Err("STRUCT-TREE-EMPTY", "Structure tree contains no structure elements.");
                return;
            }
            if (elements.All(e => e.GetName("S") != "Document"))
                Warn("STRUCT-DOCUMENT", "Structure tree has no /Document root element.");

            bool hasTd = elements.Any(e => e.GetName("S") == "TD");
            bool hasTh = elements.Any(e => e.GetName("S") == "TH");
            if (hasTd && !hasTh)
                Err("TABLE-HEADER", $"{Name} requires header cells (TH) so data cells (TD) can be associated with their headers.");

            int lastHeading = 0;
            foreach (PdfDict element in elements)
            {
                string type = element.GetName("S") ?? string.Empty;
                if (IsUa2)
                {
                    string? ns = reader.Resolve(element.Get("NS") ?? new PdfNull()) is PdfDict nsDict
                        && nsDict.Get("NS") is PdfString nsString
                        ? PdfDocumentReader.DecodePdfTextString(nsString.Bytes) : null;
                    if (ns is null)
                        Warn("STRUCT-NAMESPACE",
                            $"Structure element /{type} has no explicit /NS; PDF/UA-2 elements should declare the PDF 2.0 standard structure namespace.");
                    else if (ns != "http://iso.org/pdf2/ssn" && ns != "http://iso.org/pdf/ssn")
                        Warn("STRUCT-NAMESPACE",
                            $"Structure element /{type} uses non-standard namespace '{ns}' without a checked role mapping.");
                }
                if (type == "Figure"
                    && element.Get("Alt") is null && element.Get("ActualText") is null)
                    Err("FIGURE-ALT", $"{Name} requires /Alt or /ActualText on every Figure structure element.");
                if (IsUa2 && type == "TH")
                {
                    bool hasScope = reader.Resolve(element.Get("A") ?? new PdfNull()) is PdfDict attrs
                        && attrs.GetName("Scope") is not null;
                    if (!hasScope)
                        Warn("TABLE-HEADER-SCOPE", "TH structure element has no /Scope attribute (Table attribute owner).");
                }
                if (type.Length == 2 && type[0] == 'H' && char.IsDigit(type[1]))
                {
                    int level = type[1] - '0';
                    if (lastHeading > 0 && level > lastHeading + 1)
                        Warn("HEADING-ORDER", $"Heading level jumps from H{lastHeading} to H{level}.");
                    lastHeading = level;
                }
            }
            _ = xmp;
        }

        private void CheckPageBoxes()
        {
            for (int i = 0; i < reader.Pages.Count; i++)
            {
                PdfPageNode page = reader.Pages[i];
                double[]? media = reader.ReadBox(page.Dict.Get("MediaBox")) ?? page.InheritedMediaBox;
                double[]? trim = reader.ReadBox(page.Dict.Get("TrimBox"));
                double[]? bleed = reader.ReadBox(page.Dict.Get("BleedBox"));
                if (trim is null)
                {
                    Err("TRIMBOX", $"Page {i + 1} has no /TrimBox; PDF/X-4 requires the finished page size on every page.");
                    continue;
                }
                if (page.Dict.Get("ArtBox") is not null)
                    Err("ARTBOX", $"Page {i + 1} defines both /TrimBox and /ArtBox, which PDF/X-4 forbids.");
                if (media is not null && !Contains(media, trim))
                    Err("TRIMBOX-OUTSIDE-MEDIABOX", $"Page {i + 1} /TrimBox extends outside /MediaBox.");
                if (bleed is not null && media is not null && !Contains(media, bleed))
                    Err("BLEEDBOX-OUTSIDE-MEDIABOX", $"Page {i + 1} /BleedBox extends outside /MediaBox.");
                if (bleed is not null && !Contains(bleed, trim))
                    Warn("TRIMBOX-OUTSIDE-BLEEDBOX", $"Page {i + 1} /TrimBox extends outside /BleedBox.");
            }
        }

        private static bool Contains(double[] outer, double[] inner) =>
            inner[0] >= outer[0] - 0.01 && inner[1] >= outer[1] - 0.01
            && inner[2] <= outer[2] + 0.01 && inner[3] <= outer[3] + 0.01;
    }
}
