namespace Muonroi.Pdf.Governance.Policies;

/// <summary>
/// Policy profile for enterprise designer templates (registry content authored in Studio):
/// strict structural limits and the same security checks as print policies (no script,
/// no external @import, no animation/transition, safe link schemes, barcode whitelist),
/// but the layout features template authors actually use are allowed —
/// <c>border-collapse:collapse</c>, flex/grid, float and absolute positioning.
/// This is the default policy for <c>IPdfTemplateRenderer</c> renders; hosts may still
/// pass an explicit stricter policy per render.
/// </summary>
public sealed class DesignerPrintPolicy : IPdfCssPolicy
{
    private readonly LegacyPrintPolicy _inner = LegacyPrintPolicy.ForDesigner();

    /// <inheritdoc />
    public string Id => _inner.Id;

    /// <inheritdoc />
    public PdfPolicyLimits Limits => _inner.Limits;

    /// <inheritdoc />
    public ValueTask<PolicyValidationResult> ValidateAsync(
        IPdfDocumentContext context,
        CancellationToken ct = default) => _inner.ValidateAsync(context, ct);
}
