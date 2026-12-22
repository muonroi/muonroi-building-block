namespace Muonroi.Pdf.Abstractions;

/// <summary>
/// Kind of interactive AcroForm field (ISO 32000-1 §12.7) emitted by the writer.
/// </summary>
public enum PdfFormFieldType
{
    /// <summary>Free-text field (<c>/FT /Tx</c>).</summary>
    Text = 0,

    /// <summary>Single check box (<c>/FT /Btn</c> without the radio flag).</summary>
    CheckBox = 1,

    /// <summary>
    /// One choice of a radio-button group (<c>/FT /Btn</c> with the radio flag).
    /// All fields sharing the same <see cref="PdfFormField.Name"/> form one group;
    /// each carries a distinct <see cref="PdfFormField.ExportValue"/>.
    /// </summary>
    RadioButton = 2,

    /// <summary>Drop-down choice field (<c>/FT /Ch</c> with the combo flag, non-editable).</summary>
    DropDown = 3,
}

/// <summary>
/// One fillable AcroForm field placed at an absolute position on a page.
/// Attach fields to a render via <see cref="PdfRenderOptions.FormFields"/>; they are
/// emitted as real widget annotations plus entries in the catalog <c>/AcroForm</c>
/// dictionary, alongside (not instead of) the optional signature field.
/// </summary>
/// <remarks>
/// Coordinates are PDF points with the origin at the <b>top-left</b> of the page,
/// matching <see cref="PdfSignatureAppearance"/> and the layout engine.
/// Prefer the factory methods (<see cref="Text"/>, <see cref="CheckBox"/>,
/// <see cref="Radio"/>, <see cref="DropDown"/>) over setting properties by hand —
/// they fill in the type-specific invariants.
/// </remarks>
public sealed record PdfFormField
{
    /// <summary>
    /// Fully-qualified field name (<c>/T</c>). Must be non-empty, unique within the
    /// document (except radio choices, which share a name to form a group), and must
    /// not contain <c>.</c> (the hierarchy separator) — use e.g. <c>customer_name</c>.
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Field kind. Default <see cref="PdfFormFieldType.Text"/>.</summary>
    public PdfFormFieldType Type { get; init; } = PdfFormFieldType.Text;

    /// <summary>Zero-based page index the widget is placed on. Must exist in the rendered document.</summary>
    public int PageIndex { get; init; }

    /// <summary>Left offset in points from the page left edge.</summary>
    public float X { get; init; }

    /// <summary>Top offset in points from the page top edge.</summary>
    public float Y { get; init; }

    /// <summary>Widget width in points. Must be positive.</summary>
    public float Width { get; init; } = 160f;

    /// <summary>Widget height in points. Must be positive.</summary>
    public float Height { get; init; } = 18f;

    /// <summary>
    /// Default/current value (<c>/V</c> and <c>/DV</c>).
    /// Text/drop-down: the literal value (drop-down must be one of <see cref="Options"/>).
    /// Check box: <c>"true"</c>/<c>"false"</c> (or the <see cref="ExportValue"/>).
    /// Radio group: set on any one choice to the <see cref="ExportValue"/> that starts selected.
    /// </summary>
    public string? DefaultValue { get; init; }

    /// <summary>Choice list for <see cref="PdfFormFieldType.DropDown"/> (<c>/Opt</c>). Required, non-empty, distinct.</summary>
    public IReadOnlyList<string> Options { get; init; } = Array.Empty<string>();

    /// <summary>
    /// On-state name for check box / radio choice (the value submitted when selected).
    /// Defaults to <c>"Yes"</c> for a check box; required and distinct per radio choice.
    /// Must be a valid PDF name token (letters, digits, <c>_</c>, <c>-</c>).
    /// </summary>
    public string? ExportValue { get; init; }

    /// <summary>Read-only flag (<c>/Ff</c> bit 1): viewer must not allow editing.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Required flag (<c>/Ff</c> bit 2): viewer should demand a value before submit.</summary>
    public bool Required { get; init; }

    /// <summary>Multi-line text field (<c>/Ff</c> bit 13). Text fields only.</summary>
    public bool Multiline { get; init; }

    /// <summary>Maximum input length (<c>/MaxLen</c>). Text fields only; null = unlimited.</summary>
    public int? MaxLength { get; init; }

    /// <summary>Font size in points for the field appearance (<c>/DA</c>). 0 = auto-size.</summary>
    public float FontSize { get; init; } = 11f;

    /// <summary>Alternate field name / tooltip (<c>/TU</c>), shown by viewers and screen readers.</summary>
    public string? Tooltip { get; init; }

    /// <summary>Creates a free-text field.</summary>
    public static PdfFormField Text(
        string name, int pageIndex, float x, float y, float width = 160f, float height = 18f,
        string? defaultValue = null, bool readOnly = false, bool required = false,
        bool multiline = false, int? maxLength = null, float fontSize = 11f, string? tooltip = null) =>
        new()
        {
            Name = name, Type = PdfFormFieldType.Text, PageIndex = pageIndex,
            X = x, Y = y, Width = width, Height = height, DefaultValue = defaultValue,
            ReadOnly = readOnly, Required = required, Multiline = multiline,
            MaxLength = maxLength, FontSize = fontSize, Tooltip = tooltip,
        };

    /// <summary>Creates a check box. <paramref name="isChecked"/> sets the initial on/off state.</summary>
    public static PdfFormField CheckBox(
        string name, int pageIndex, float x, float y, float size = 14f,
        bool isChecked = false, bool readOnly = false, bool required = false,
        string exportValue = "Yes", string? tooltip = null) =>
        new()
        {
            Name = name, Type = PdfFormFieldType.CheckBox, PageIndex = pageIndex,
            X = x, Y = y, Width = size, Height = size,
            DefaultValue = isChecked ? "true" : "false",
            ExportValue = exportValue, ReadOnly = readOnly, Required = required, Tooltip = tooltip,
        };

    /// <summary>
    /// Creates one radio choice. Repeat with the same <paramref name="groupName"/> and a
    /// distinct <paramref name="exportValue"/> per choice; pass
    /// <paramref name="selectedExportValue"/> (on any one choice) to pre-select a choice.
    /// </summary>
    public static PdfFormField Radio(
        string groupName, string exportValue, int pageIndex, float x, float y, float size = 14f,
        string? selectedExportValue = null, bool readOnly = false, bool required = false,
        string? tooltip = null) =>
        new()
        {
            Name = groupName, Type = PdfFormFieldType.RadioButton, PageIndex = pageIndex,
            X = x, Y = y, Width = size, Height = size, ExportValue = exportValue,
            DefaultValue = selectedExportValue, ReadOnly = readOnly, Required = required,
            Tooltip = tooltip,
        };

    /// <summary>Creates a non-editable drop-down choice field.</summary>
    public static PdfFormField DropDown(
        string name, IReadOnlyList<string> options, int pageIndex, float x, float y,
        float width = 160f, float height = 18f, string? defaultValue = null,
        bool readOnly = false, bool required = false, float fontSize = 11f, string? tooltip = null) =>
        new()
        {
            Name = name, Type = PdfFormFieldType.DropDown, PageIndex = pageIndex,
            X = x, Y = y, Width = width, Height = height, Options = options,
            DefaultValue = defaultValue, ReadOnly = readOnly, Required = required,
            FontSize = fontSize, Tooltip = tooltip,
        };
}
