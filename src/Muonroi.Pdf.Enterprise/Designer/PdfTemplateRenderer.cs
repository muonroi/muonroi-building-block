#pragma warning disable CS1591 // Designer/lifecycle API documented at type level
using System.Text;
using System.Text.Json;
using Muonroi.Pdf.Governance.Policies;

namespace Muonroi.Pdf.Enterprise.Designer;

/// <summary>Options for designer template rendering / preview.</summary>
public sealed record PdfTemplateRenderOptions
{
    public PdfBindingMissingMode MissingMode { get; init; } = PdfBindingMissingMode.Strict;
    public string Culture { get; init; } = "vi-VN";
    public PdfBindingLimits Limits { get; init; } = new();
    /// <summary>Base render options; Policy defaults to DesignerPrintPolicy when null (strict limits/security, designer layout allowed).</summary>
    public PdfRenderOptions RenderOptions { get; init; } = new();
    public string? TemplateId { get; init; }
    public string? TemplateVersion { get; init; }
    public string? WorkflowId { get; init; }
    public string? TraceId { get; init; }
    /// <summary>Embed trace JSON as PDF/A-3 attachment (upgrades conformance to A3b when None).</summary>
    public bool EmbedTraceJson { get; init; }
}

/// <summary>Designer render result: PDF + bound HTML + diagnostics.</summary>
public sealed record PdfTemplateRenderResult(
    byte[] Pdf, string BoundHtml, PdfRenderResult Render,
    IReadOnlyList<PdfBindingDiagnostic> BindingDiagnostics);

/// <summary>
/// Enterprise designer renderer (gate <c>pdf.designer</c>): binds rule/workflow facts
/// into a template, then renders with the designer policy profile. Preview = same path, caller
/// discards bytes; bound HTML returned for debugging.
/// </summary>
public interface IPdfTemplateRenderer
{
    Task<PdfTemplateRenderResult> RenderAsync(
        string templateHtml, IReadOnlyDictionary<string, object?> facts,
        PdfTemplateRenderOptions? options = null, CancellationToken cancellationToken = default);
    PdfBindingSchema ExtractSchema(string templateHtml);
}

public sealed class PdfTemplateRenderer(IMPdfService pdf, IFeatureGate gate) : IPdfTemplateRenderer
{
    public PdfBindingSchema ExtractSchema(string templateHtml)
    {
        gate.EnsureFeatureOrThrow(CapabilityKeys.PdfDesigner);
        return PdfTemplateBinding.ExtractSchema(templateHtml);
    }

    public async Task<PdfTemplateRenderResult> RenderAsync(
        string templateHtml, IReadOnlyDictionary<string, object?> facts,
        PdfTemplateRenderOptions? options = null, CancellationToken cancellationToken = default)
    {
        gate.EnsureFeatureOrThrow(CapabilityKeys.PdfDesigner);
        options ??= new PdfTemplateRenderOptions();
        PdfBindingResult bound = PdfTemplateBinding.Bind(
            templateHtml, facts, options.MissingMode, options.Culture, options.Limits);

        PdfRenderOptions render = options.RenderOptions with
        {
            Policy = options.RenderOptions.Policy ?? new DesignerPrintPolicy(),
            TemplateId = options.TemplateId ?? options.RenderOptions.TemplateId,
            CorrelationId = options.TraceId ?? options.RenderOptions.CorrelationId,
            Metadata = StampMetadata(options),
        };
        if (options.EmbedTraceJson)
        {
            var attachments = (render.Attachments ?? []).ToList();
            attachments.Add(new PdfAttachment
            {
                FileName = "muonroi-trace.json",
                MimeType = "application/json",
                Description = "Rule/workflow trace for this document",
                Relationship = PdfAttachmentRelationship.Supplement,
                Data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    templateId = options.TemplateId,
                    templateVersion = options.TemplateVersion,
                    workflowId = options.WorkflowId,
                    traceId = options.TraceId,
                    facts,
                })),
            });
            render = render with
            {
                Attachments = attachments,
                Conformance = render.Conformance == PdfAConformance.None
                    ? PdfAConformance.PdfA3b : render.Conformance,
            };
        }
        (byte[] bytes, PdfRenderResult meta) =
            await pdf.RenderToBytesAsync(bound.Html, render, cancellationToken);
        return new PdfTemplateRenderResult(bytes, bound.Html, meta, bound.Diagnostics);
    }

    private PdfDocumentMetadata StampMetadata(PdfTemplateRenderOptions o)
    {
        PdfDocumentMetadata m = o.RenderOptions.Metadata ?? new PdfDocumentMetadata();
        var keywords = new List<string>();
        if (!string.IsNullOrEmpty(m.Keywords)) keywords.Add(m.Keywords);
        if (o.TemplateId is not null) keywords.Add($"muonroi-template:{o.TemplateId}@{o.TemplateVersion ?? "latest"}");
        if (o.WorkflowId is not null) keywords.Add($"muonroi-workflow:{o.WorkflowId}");
        if (o.TraceId is not null) keywords.Add($"muonroi-trace:{o.TraceId}");
        return m with { Keywords = string.Join(", ", keywords), Creator = m.Creator ?? "Muonroi Pdf Designer" };
    }
}
