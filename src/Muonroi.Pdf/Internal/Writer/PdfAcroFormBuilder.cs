namespace Muonroi.Pdf.Internal.Writer;

// AcroForm (ISO 32000-1 §12.7) emission for PdfRenderOptions.FormFields:
// text (/Tx), check box + radio group (/Btn), drop-down choice (/Ch combo).
// Every widget gets a generated appearance stream (/AP /N) so default values are
// visible exactly as generated (including Vietnamese text via an embedded font
// when its subset covers the value); /NeedAppearances is therefore left unset
// (false), which also keeps PDF/A-2b output conformant. Viewers regenerate the
// appearance from /DA when the user edits the field.
// Security invariant preserved: no /JavaScript, /AA, /A actions are ever emitted.
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal sealed class PdfAcroFormBuilder
{
    private const int FlagReadOnly = 1 << 0;
    private const int FlagRequired = 1 << 1;
    private const int FlagTextMultiline = 1 << 12;
    private const int FlagBtnRadio = 1 << 15;
    private const int FlagChoiceCombo = 1 << 17;

    private sealed class WidgetPlan
    {
        public required PdfFormField Field { get; init; }
        public required int WidgetId { get; init; }
        public required int AppearanceId { get; init; }
        public int OffAppearanceId { get; init; } = -1;
        public int ParentId { get; init; } = -1; // radio group parent; -1 = merged field+widget
        public bool IsOn { get; init; }
    }

    private sealed class FieldPlan
    {
        public required PdfFormField Field { get; init; } // representative field (group props for radio)
        public required int FieldId { get; init; }        // top-level /Fields entry
        public List<WidgetPlan> Widgets { get; } = new();
        public string? SelectedExport { get; init; }      // radio: selected choice export value
    }

    private readonly List<FieldPlan> _fields;

    private PdfAcroFormBuilder(List<FieldPlan> fields) => _fields = fields;

    /// <summary>Widget object ids placed on <paramref name="pageIndex"/> (for the page /Annots array).</summary>
    public IReadOnlyList<int> WidgetIdsOnPage(int pageIndex) =>
        _fields.SelectMany(f => f.Widgets)
            .Where(w => w.Field.PageIndex == pageIndex)
            .Select(w => w.WidgetId)
            .ToArray();

    /// <summary>
    /// Validates the fields and reserves every object id up front (so page
    /// dictionaries can reference widget ids before the field objects are emitted,
    /// which streaming mode requires). Returns null when there are no fields —
    /// the caller then emits byte-identical output to a form-less render.
    /// </summary>
    public static PdfAcroFormBuilder? Prepare(
        IReadOnlyList<PdfFormField>? fields,
        int pageCount,
        Func<int> reserveId,
        string? signatureFieldName)
    {
        if (fields is null || fields.Count == 0) return null;

        foreach (PdfFormField field in fields) Validate(field, pageCount);
        if (signatureFieldName is not null &&
            fields.Any(f => string.Equals(f.Name, signatureFieldName, StringComparison.Ordinal)))
        {
            throw new PdfFormatException("FORM-NAME-CONFLICT",
                $"Form field name '{signatureFieldName}' collides with the signature field name.");
        }

        var plans = new List<FieldPlan>();
        var byName = new Dictionary<string, List<PdfFormField>>(StringComparer.Ordinal);
        foreach (PdfFormField field in fields)
        {
            if (!byName.TryGetValue(field.Name, out List<PdfFormField>? group))
            {
                group = new List<PdfFormField>();
                byName[field.Name] = group;
            }
            group.Add(field);
        }

        // Preserve first-appearance order of field names.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (PdfFormField field in fields)
        {
            if (!seen.Add(field.Name)) continue;
            List<PdfFormField> group = byName[field.Name];
            bool isRadio = field.Type == PdfFormFieldType.RadioButton;
            if (group.Count > 1 && !isRadio)
                throw new PdfFormatException("FORM-DUPLICATE-NAME",
                    $"Duplicate form field name '{field.Name}'; only radio choices may share a name.");
            if (isRadio && group.Any(f => f.Type != PdfFormFieldType.RadioButton))
                throw new PdfFormatException("FORM-DUPLICATE-NAME",
                    $"Form field name '{field.Name}' mixes radio choices with another field type.");

            plans.Add(isRadio
                ? PrepareRadioGroup(group, reserveId)
                : PrepareSingleField(field, reserveId));
        }

        return new PdfAcroFormBuilder(plans);
    }

    private static FieldPlan PrepareSingleField(PdfFormField field, Func<int> reserveId)
    {
        int fieldId = reserveId();
        var plan = new FieldPlan { Field = field, FieldId = fieldId };
        plan.Widgets.Add(new WidgetPlan
        {
            Field = field,
            WidgetId = fieldId,
            AppearanceId = reserveId(),
            OffAppearanceId = field.Type == PdfFormFieldType.CheckBox ? reserveId() : -1,
            IsOn = field.Type == PdfFormFieldType.CheckBox && IsChecked(field),
        });
        return plan;
    }

    private static FieldPlan PrepareRadioGroup(List<PdfFormField> choices, Func<int> reserveId)
    {
        PdfFormField first = choices[0];
        var exports = new HashSet<string>(StringComparer.Ordinal);
        foreach (PdfFormField choice in choices)
        {
            if (!exports.Add(choice.ExportValue ?? string.Empty))
                throw new PdfFormatException("FORM-RADIO-DUPLICATE-EXPORT",
                    $"Radio group '{first.Name}' has duplicate export value '{choice.ExportValue}'.");
            if (choice.ReadOnly != first.ReadOnly || choice.Required != first.Required)
                throw new PdfFormatException("FORM-RADIO-FLAG-MISMATCH",
                    $"Radio choices of '{first.Name}' must agree on ReadOnly/Required.");
        }

        string? selected = null;
        foreach (PdfFormField choice in choices)
        {
            if (string.IsNullOrEmpty(choice.DefaultValue)) continue;
            if (selected is not null && selected != choice.DefaultValue)
                throw new PdfFormatException("FORM-RADIO-MULTIPLE-DEFAULTS",
                    $"Radio group '{first.Name}' has conflicting default selections.");
            selected = choice.DefaultValue;
        }
        if (selected is not null && !exports.Contains(selected))
            throw new PdfFormatException("FORM-RADIO-UNKNOWN-DEFAULT",
                $"Radio group '{first.Name}' default '{selected}' is not one of its export values.");

        var plan = new FieldPlan { Field = first, FieldId = reserveId(), SelectedExport = selected };
        foreach (PdfFormField choice in choices)
        {
            plan.Widgets.Add(new WidgetPlan
            {
                Field = choice,
                WidgetId = reserveId(),
                AppearanceId = reserveId(),
                OffAppearanceId = reserveId(),
                ParentId = plan.FieldId,
                IsOn = selected is not null && choice.ExportValue == selected,
            });
        }
        return plan;
    }

    private static bool IsChecked(PdfFormField field)
    {
        string? value = field.DefaultValue;
        if (string.IsNullOrEmpty(value)) return false;
        if (value is "true" or "True" or "TRUE" or "1" or "yes" or "Yes") return true;
        if (value is "false" or "False" or "FALSE" or "0" or "no" or "No" or "Off") return false;
        if (value == (field.ExportValue ?? "Yes")) return true;
        throw new PdfFormatException("FORM-CHECKBOX-VALUE",
            $"Check box '{field.Name}' default value '{value}' is not a boolean or its export value.");
    }

    private static void Validate(PdfFormField field, int pageCount)
    {
        if (field is null)
            throw new PdfFormatException("FORM-NULL-FIELD", "FormFields must not contain null entries.");
        if (string.IsNullOrWhiteSpace(field.Name) || field.Name.Contains('.') ||
            field.Name.Any(c => c < 0x20))
            throw new PdfFormatException("FORM-INVALID-NAME",
                $"Form field name '{field.Name}' is empty or contains '.'/control characters.");
        if (field.PageIndex < 0 || field.PageIndex >= pageCount)
            throw new PdfFormatException("FORM-PAGE-OUT-OF-RANGE",
                $"Form field '{field.Name}' targets page {field.PageIndex} but the document has {pageCount} page(s).");
        if (!float.IsFinite(field.X) || !float.IsFinite(field.Y) ||
            !float.IsFinite(field.Width) || !float.IsFinite(field.Height) ||
            field.Width <= 0 || field.Height <= 0)
            throw new PdfFormatException("FORM-INVALID-RECT",
                $"Form field '{field.Name}' has a non-finite position or non-positive size.");
        if (!float.IsFinite(field.FontSize) || field.FontSize < 0)
            throw new PdfFormatException("FORM-INVALID-FONT-SIZE",
                $"Form field '{field.Name}' font size must be finite and >= 0 (0 = auto).");

        switch (field.Type)
        {
            case PdfFormFieldType.Text:
                if (field.Options.Count > 0 || field.ExportValue is not null)
                    throw new PdfFormatException("FORM-TEXT-OPTIONS",
                        $"Text field '{field.Name}' must not set Options/ExportValue.");
                if (field.MaxLength is { } max && max <= 0)
                    throw new PdfFormatException("FORM-INVALID-MAXLEN",
                        $"Text field '{field.Name}' MaxLength must be positive.");
                if (field.MaxLength is { } limit && field.DefaultValue is { } dv && dv.Length > limit)
                    throw new PdfFormatException("FORM-DEFAULT-TOO-LONG",
                        $"Text field '{field.Name}' default value exceeds MaxLength {limit}.");
                break;
            case PdfFormFieldType.CheckBox:
            case PdfFormFieldType.RadioButton:
                if (field.Options.Count > 0 || field.Multiline || field.MaxLength is not null)
                    throw new PdfFormatException("FORM-BTN-OPTIONS",
                        $"Button field '{field.Name}' must not set Options/Multiline/MaxLength.");
                string export = field.ExportValue ?? "Yes";
                if (field.Type == PdfFormFieldType.RadioButton && field.ExportValue is null)
                    throw new PdfFormatException("FORM-RADIO-EXPORT-REQUIRED",
                        $"Radio choice of '{field.Name}' requires an ExportValue.");
                if (export == "Off" || export.Length == 0 ||
                    export.Any(c => !(char.IsLetterOrDigit(c) || c is '_' or '-')))
                    throw new PdfFormatException("FORM-INVALID-EXPORT",
                        $"Button field '{field.Name}' export value '{export}' must be a PDF name token other than 'Off'.");
                break;
            case PdfFormFieldType.DropDown:
                if (field.Multiline || field.MaxLength is not null || field.ExportValue is not null)
                    throw new PdfFormatException("FORM-CHOICE-OPTIONS",
                        $"Drop-down field '{field.Name}' must not set Multiline/MaxLength/ExportValue.");
                if (field.Options.Count == 0 || field.Options.Any(string.IsNullOrEmpty) ||
                    field.Options.Distinct(StringComparer.Ordinal).Count() != field.Options.Count)
                    throw new PdfFormatException("FORM-CHOICE-EMPTY-OPTIONS",
                        $"Drop-down field '{field.Name}' requires non-empty, distinct options.");
                if (field.DefaultValue is not null && !field.Options.Contains(field.DefaultValue))
                    throw new PdfFormatException("FORM-CHOICE-UNKNOWN-DEFAULT",
                        $"Drop-down field '{field.Name}' default '{field.DefaultValue}' is not one of its options.");
                break;
            default:
                throw new PdfFormatException("FORM-UNKNOWN-TYPE",
                    $"Form field '{field.Name}' has unknown type {(int)field.Type}.");
        }
    }

    /// <summary>
    /// Catalog <c>/AcroForm</c> entry merging the form fields with the optional
    /// signature widget. When only a signature exists the caller keeps the legacy
    /// fragment, so signature-only output stays byte-identical.
    /// </summary>
    public string CatalogFragment(
        int signatureWidgetId, Func<string, int, string> formatString, int catalogId)
    {
        var sb = new StringBuilder(" /AcroForm << /Fields [");
        if (signatureWidgetId > 0) sb.Append($" {signatureWidgetId} 0 R");
        foreach (FieldPlan plan in _fields) sb.Append($" {plan.FieldId} 0 R");
        sb.Append(" ]");
        if (signatureWidgetId > 0) sb.Append(" /SigFlags 3");
        sb.Append(" /DR << /Font << /Helv << /Type /Font /Subtype /Type1 /BaseFont /Helvetica" +
                  " /Encoding /WinAnsiEncoding >> >> >>");
        sb.Append($" /DA {formatString("/Helv 0 Tf 0 g", catalogId)}");
        sb.Append(" >>");
        return sb.ToString();
    }

    /// <summary>Emits every field/widget/appearance object into the store.</summary>
    public void Emit(
        IPdfObjectStore store,
        IPdfStreamEncryptor? encryptor,
        float pageHeightPt,
        int[] pageObjIds,
        IReadOnlyList<(string ResourceName, int Type0Id, string Family)> fontResources,
        IReadOnlyDictionary<string, Dictionary<int, ushort>> cpToNewGidMap,
        Func<string, int, string> formatString)
    {
        foreach (FieldPlan plan in _fields)
        {
            foreach (WidgetPlan widget in plan.Widgets)
                EmitAppearances(store, encryptor, widget, fontResources, cpToNewGidMap);

            if (plan.Field.Type == PdfFormFieldType.RadioButton)
            {
                foreach (WidgetPlan widget in plan.Widgets)
                    EmitRadioWidget(store, widget, pageHeightPt, pageObjIds);
                EmitRadioParent(store, plan, formatString);
            }
            else
            {
                EmitMergedField(store, plan, pageHeightPt, pageObjIds, formatString);
            }
        }
    }

    private static int CommonFlags(PdfFormField field) =>
        (field.ReadOnly ? FlagReadOnly : 0) | (field.Required ? FlagRequired : 0);

    private static string Rect(PdfFormField field, float pageHeightPt)
    {
        float llx = field.X;
        float lly = pageHeightPt - field.Y - field.Height;
        float urx = field.X + field.Width;
        float ury = pageHeightPt - field.Y;
        return $"[{F(llx)} {F(lly)} {F(urx)} {F(ury)}]";
    }

    private static string F(float value) => value.ToString("F2", CultureInfo.InvariantCulture);

    private static void EmitMergedField(
        IPdfObjectStore store, FieldPlan plan, float pageHeightPt,
        int[] pageObjIds, Func<string, int, string> formatString)
    {
        PdfFormField field = plan.Field;
        WidgetPlan widget = plan.Widgets[0];
        int id = plan.FieldId;
        string export = field.ExportValue ?? "Yes";

        store.WriteObject(id, w =>
        {
            w.WriteRaw("<< /Type /Annot /Subtype /Widget");
            w.WriteRaw(field.Type switch
            {
                PdfFormFieldType.Text => " /FT /Tx",
                PdfFormFieldType.CheckBox => " /FT /Btn",
                PdfFormFieldType.DropDown => " /FT /Ch",
                _ => string.Empty,
            });
            w.WriteRaw($" /T {formatString(field.Name, id)}");
            if (!string.IsNullOrEmpty(field.Tooltip))
                w.WriteRaw($" /TU {formatString(field.Tooltip ?? string.Empty, id)}");
            w.WriteRaw($" /Rect {Rect(field, pageHeightPt)} /F 4");
            if (pageObjIds.Length > 0)
                w.WriteRaw($" /P {pageObjIds[field.PageIndex]} 0 R");
            w.WriteRaw(" /Border [0 0 1] /BS << /W 1 /S /S >>" +
                       " /MK << /BG [1 1 1] /BC [0.4 0.4 0.4] >>");

            int flags = CommonFlags(field);
            switch (field.Type)
            {
                case PdfFormFieldType.Text:
                    if (field.Multiline) flags |= FlagTextMultiline;
                    if (flags != 0) w.WriteRaw($" /Ff {flags}");
                    w.WriteRaw($" /DA {formatString($"/Helv {F(field.FontSize)} Tf 0 g", id)}");
                    if (field.MaxLength is { } max) w.WriteRaw($" /MaxLen {max}");
                    if (field.DefaultValue is not null)
                    {
                        string v = formatString(field.DefaultValue, id);
                        w.WriteRaw($" /V {v} /DV {v}");
                    }
                    w.WriteRaw($" /AP << /N {widget.AppearanceId} 0 R >>");
                    break;
                case PdfFormFieldType.CheckBox:
                    if (flags != 0) w.WriteRaw($" /Ff {flags}");
                    string state = widget.IsOn ? export : "Off";
                    w.WriteRaw($" /V /{state} /DV /{state} /AS /{state}");
                    w.WriteRaw($" /AP << /N << /{export} {widget.AppearanceId} 0 R" +
                               $" /Off {widget.OffAppearanceId} 0 R >> >>");
                    break;
                case PdfFormFieldType.DropDown:
                    flags |= FlagChoiceCombo;
                    w.WriteRaw($" /Ff {flags}");
                    w.WriteRaw($" /DA {formatString($"/Helv {F(field.FontSize)} Tf 0 g", id)}");
                    w.WriteRaw(" /Opt [");
                    foreach (string option in field.Options)
                        w.WriteRaw($" {formatString(option, id)}");
                    w.WriteRaw(" ]");
                    if (field.DefaultValue is not null)
                    {
                        string v = formatString(field.DefaultValue, id);
                        int index = field.Options.ToList().IndexOf(field.DefaultValue);
                        w.WriteRaw($" /V {v} /DV {v} /TI {index}");
                    }
                    w.WriteRaw($" /AP << /N {widget.AppearanceId} 0 R >>");
                    break;
            }
            w.WriteRawLine(" >>");
        });
    }

    private static void EmitRadioParent(
        IPdfObjectStore store, FieldPlan plan, Func<string, int, string> formatString)
    {
        PdfFormField field = plan.Field;
        int id = plan.FieldId;
        int flags = CommonFlags(field) | FlagBtnRadio;
        string state = plan.SelectedExport ?? "Off";
        store.WriteObject(id, w =>
        {
            w.WriteRaw("<< /FT /Btn");
            w.WriteRaw($" /T {formatString(field.Name, id)}");
            if (!string.IsNullOrEmpty(field.Tooltip))
                w.WriteRaw($" /TU {formatString(field.Tooltip ?? string.Empty, id)}");
            w.WriteRaw($" /Ff {flags} /V /{state} /DV /{state} /Kids [");
            foreach (WidgetPlan widget in plan.Widgets)
                w.WriteRaw($" {widget.WidgetId} 0 R");
            w.WriteRawLine(" ] >>");
        });
    }

    private static void EmitRadioWidget(
        IPdfObjectStore store, WidgetPlan widget, float pageHeightPt, int[] pageObjIds)
    {
        PdfFormField field = widget.Field;
        string export = field.ExportValue ?? "Yes";
        string state = widget.IsOn ? export : "Off";
        store.WriteObject(widget.WidgetId, w =>
        {
            w.WriteRaw("<< /Type /Annot /Subtype /Widget");
            w.WriteRaw($" /Parent {widget.ParentId} 0 R");
            w.WriteRaw($" /Rect {Rect(field, pageHeightPt)} /F 4 /AS /{state}");
            if (pageObjIds.Length > 0)
                w.WriteRaw($" /P {pageObjIds[field.PageIndex]} 0 R");
            w.WriteRaw(" /Border [0 0 1] /BS << /W 1 /S /S >>" +
                       " /MK << /BG [1 1 1] /BC [0.4 0.4 0.4] >>");
            w.WriteRaw($" /AP << /N << /{export} {widget.AppearanceId} 0 R" +
                       $" /Off {widget.OffAppearanceId} 0 R >> >>");
            w.WriteRawLine(" >>");
        });
    }

    // ── appearance streams ────────────────────────────────────────────────────

    private static void EmitAppearances(
        IPdfObjectStore store, IPdfStreamEncryptor? encryptor, WidgetPlan widget,
        IReadOnlyList<(string ResourceName, int Type0Id, string Family)> fontResources,
        IReadOnlyDictionary<string, Dictionary<int, ushort>> cpToNewGidMap)
    {
        PdfFormField field = widget.Field;
        switch (field.Type)
        {
            case PdfFormFieldType.CheckBox:
                WriteAppearance(store, encryptor, widget.AppearanceId, field,
                    CheckBoxContent(field, isOn: true), fontDict: null);
                WriteAppearance(store, encryptor, widget.OffAppearanceId, field,
                    CheckBoxContent(field, isOn: false), fontDict: null);
                break;
            case PdfFormFieldType.RadioButton:
                WriteAppearance(store, encryptor, widget.AppearanceId, field,
                    RadioContent(field, isOn: true), fontDict: null);
                WriteAppearance(store, encryptor, widget.OffAppearanceId, field,
                    RadioContent(field, isOn: false), fontDict: null);
                break;
            default:
                (string content, string? fontDict) = TextContent(field, fontResources, cpToNewGidMap);
                WriteAppearance(store, encryptor, widget.AppearanceId, field, content, fontDict);
                break;
        }
    }

    private static void WriteAppearance(
        IPdfObjectStore store, IPdfStreamEncryptor? encryptor, int objectId,
        PdfFormField field, string content, string? fontDict)
    {
        byte[] compressed = Compress(Encoding.ASCII.GetBytes(content));
        byte[] payload = encryptor is not null
            ? encryptor.EncryptData(compressed, objectId)
            : compressed;
        store.WriteObject(objectId, w =>
        {
            w.WriteRaw($"<< /Type /XObject /Subtype /Form /BBox [0 0 {F(field.Width)} {F(field.Height)}]");
            w.WriteRaw(" /Resources <<");
            if (fontDict is not null) w.WriteRaw($" /Font << {fontDict} >>");
            w.WriteRaw(" >>");
            w.WriteRawLine($" /Filter /FlateDecode /Length {payload.Length} >>");
            w.WriteRawLine("stream");
            w.WriteBytes(payload);
            w.WriteRawLine("\nendstream");
        }, isStreamObject: true);
    }

    private static byte[] Compress(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private static string BoxBackground(PdfFormField field) =>
        $"q 1 1 1 rg 0 0 {F(field.Width)} {F(field.Height)} re f " +
        $"0.4 0.4 0.4 RG 1 w 0.5 0.5 {F(Math.Max(0f, field.Width - 1))} {F(Math.Max(0f, field.Height - 1))} re S Q\n";

    private static string CheckBoxContent(PdfFormField field, bool isOn)
    {
        var sb = new StringBuilder(BoxBackground(field));
        if (isOn)
        {
            float w = field.Width, h = field.Height;
            sb.Append($"q 0 0 0 RG {F(Math.Max(1.2f, w * 0.12f))} w 1 J 1 j ");
            sb.Append($"{F(w * 0.2f)} {F(h * 0.5f)} m {F(w * 0.42f)} {F(h * 0.26f)} l ");
            sb.Append($"{F(w * 0.8f)} {F(h * 0.76f)} l S Q\n");
        }
        return sb.ToString();
    }

    private static string RadioContent(PdfFormField field, bool isOn)
    {
        float cx = field.Width / 2f, cy = field.Height / 2f;
        float r = Math.Min(field.Width, field.Height) / 2f - 0.5f;
        var sb = new StringBuilder();
        sb.Append($"q 1 1 1 rg {Circle(cx, cy, r)} f 0.4 0.4 0.4 RG 1 w {Circle(cx, cy, r)} S ");
        if (isOn)
            sb.Append($"0 0 0 rg {Circle(cx, cy, r * 0.45f)} f ");
        sb.Append("Q\n");
        return sb.ToString();
    }

    private static string Circle(float cx, float cy, float r)
    {
        float k = r * 0.5523f;
        return $"{F(cx + r)} {F(cy)} m {F(cx + r)} {F(cy + k)} {F(cx + k)} {F(cy + r)} {F(cx)} {F(cy + r)} c " +
               $"{F(cx - k)} {F(cy + r)} {F(cx - r)} {F(cy + k)} {F(cx - r)} {F(cy)} c " +
               $"{F(cx - r)} {F(cy - k)} {F(cx - k)} {F(cy - r)} {F(cx)} {F(cy - r)} c " +
               $"{F(cx + k)} {F(cy - r)} {F(cx + r)} {F(cy - k)} {F(cx + r)} {F(cy)} c h";
    }

    // Text/choice appearance. Prefers an embedded document font whose subset covers
    // every character of the default value (correct Vietnamese glyphs); otherwise
    // falls back to standard Helvetica/WinAnsi (unmapped chars become '?') and the
    // viewer regenerates the appearance from /DA while editing.
    private static (string Content, string? FontDict) TextContent(
        PdfFormField field,
        IReadOnlyList<(string ResourceName, int Type0Id, string Family)> fontResources,
        IReadOnlyDictionary<string, Dictionary<int, ushort>> cpToNewGidMap)
    {
        string text = field.DefaultValue ?? string.Empty;
        float fontSize = field.FontSize > 0
            ? field.FontSize
            : Math.Clamp(field.Height - 5f, 6f, 12f);
        var sb = new StringBuilder(BoxBackground(field));

        if (field.Type == PdfFormFieldType.DropDown)
        {
            float w = field.Width, h = field.Height;
            float cx = w - 8f, cy = h / 2f;
            sb.Append($"q 0.4 0.4 0.4 RG 1 w {F(w - 16)} 1 m {F(w - 16)} {F(h - 1)} l S ");
            sb.Append($"0 0 0 rg {F(cx - 4)} {F(cy + 2)} m {F(cx + 4)} {F(cy + 2)} l {F(cx)} {F(cy - 3)} l h f Q\n");
        }
        if (text.Length == 0)
            return (sb.ToString(), null);

        (string ResourceName, int Type0Id, string Family)? embedded = null;
        Dictionary<int, ushort>? glyphs = null;
        foreach (var candidate in fontResources)
        {
            if (!cpToNewGidMap.TryGetValue(candidate.Family, out Dictionary<int, ushort>? map))
                continue;
            if (FontTextShaping.Codepoints(text).All(cp => cp is '\r' or '\n' || map.ContainsKey(cp)))
            {
                embedded = candidate;
                glyphs = map;
                break;
            }
        }

        string[] lines = field.Multiline
            ? text.Replace("\r\n", "\n").Split('\n')
            : new[] { text.Replace("\r", " ").Replace("\n", " ") };
        float lineHeight = fontSize * 1.2f;
        float firstBaseline = field.Multiline
            ? field.Height - fontSize - 3f
            : (field.Height - fontSize) / 2f + fontSize * 0.35f;

        sb.Append("q ");
        sb.Append($"1 1 {F(Math.Max(0f, field.Width - 2))} {F(Math.Max(0f, field.Height - 2))} re W n ");
        sb.Append("BT 0 g ");
        if (embedded is { } font && glyphs is not null)
        {
            sb.Append($"/{font.ResourceName} {F(fontSize)} Tf ");
            for (int i = 0; i < lines.Length; i++)
            {
                var hex = new StringBuilder();
                foreach (int cp in FontTextShaping.Codepoints(lines[i]))
                    hex.Append(glyphs.TryGetValue(cp, out ushort gid) ? gid.ToString("X4") : "0000");
                sb.Append($"1 0 0 1 3 {F(firstBaseline - i * lineHeight)} Tm <{hex}> Tj ");
            }
            sb.Append("ET Q\n");
            return (sb.ToString(), $"/{font.ResourceName} {font.Type0Id} 0 R");
        }

        sb.Append($"/Helv {F(fontSize)} Tf ");
        for (int i = 0; i < lines.Length; i++)
        {
            sb.Append($"1 0 0 1 3 {F(firstBaseline - i * lineHeight)} Tm ({EscapeWinAnsi(lines[i])}) Tj ");
        }
        sb.Append("ET Q\n");
        return (sb.ToString(),
            "/Helv << /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
    }

    private static string EscapeWinAnsi(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            switch (c)
            {
                case '(': sb.Append("\\("); break;
                case ')': sb.Append("\\)"); break;
                case '\\': sb.Append("\\\\"); break;
                default: sb.Append(c <= 0xFF ? c : '?'); break;
            }
        }
        return sb.ToString();
    }
}
