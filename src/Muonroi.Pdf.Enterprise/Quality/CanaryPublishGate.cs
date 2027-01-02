#pragma warning disable CS1591 // Designer/lifecycle API documented at type level
using Muonroi.Pdf.Enterprise.Designer;
using Muonroi.Pdf.Enterprise.Registry;
using Muonroi.Pdf.Manipulation;

namespace Muonroi.Pdf.Enterprise.Quality;

/// <summary>Canary evaluation report for a publish attempt.</summary>
public sealed record PdfCanaryReport(
    bool Passed, double Score, double Threshold, string Summary,
    IReadOnlyList<string> Diffs, bool RasterizerUsed);

/// <summary>Publish blocked by canary gate; carries the report for approval flow.</summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Typed canary exception.")]
public sealed class PdfCanaryBlockedException(PdfCanaryReport report)
    : Exception($"Canary gate blocked publish: {report.Summary}")
{
    public PdfCanaryReport Report { get; } = report;
}

/// <summary>
/// Optional page rasterizer enabling true SSIM comparison. Register the
/// built-in pure-managed implementation with <c>AddPdfCanaryRasterizer()</c>
/// (Muonroi.Pdf.Rasterizer) or supply a host rasterizer (PDFium/Poppler
/// sidecar). Without one the canary falls back to structural comparison
/// (page count + extracted-text similarity + size delta) and says so in the report.
/// </summary>
public interface IPdfPageRasterizer
{
    Task<(byte[] Rgb, int Width, int Height)> RasterizeFirstPageAsync(
        byte[] pdf, CancellationToken cancellationToken = default);
}

/// <summary>Canary publish gate (gate <c>pdf.canary</c>).</summary>
public interface IPdfCanaryPublishGate
{
    Task<PdfCanaryReport> EvaluateAsync(
        PdfManagedTemplateVersion current, PdfManagedTemplateVersion candidate,
        CancellationToken cancellationToken = default);
}

public sealed record PdfCanaryOptions
{
    /// <summary>Minimum similarity score (0..1) to pass. Default 0.98.</summary>
    public double Threshold { get; init; } = 0.98;
    /// <summary>Golden sample fact sets; candidate SampleFacts used when empty.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, object?>> GoldenSamples { get; init; } = [];
}

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Canary validation.")]
public sealed class PdfCanaryPublishGate(
    IPdfTemplateRenderer renderer, IFeatureGate gate,
    PdfCanaryOptions? options = null, IPdfPageRasterizer? rasterizer = null)
    : IPdfCanaryPublishGate
{
    private readonly PdfCanaryOptions _options = options ?? new PdfCanaryOptions();

    public async Task<PdfCanaryReport> EvaluateAsync(
        PdfManagedTemplateVersion current, PdfManagedTemplateVersion candidate,
        CancellationToken cancellationToken = default)
    {
        gate.EnsureFeatureOrThrow(CapabilityKeys.PdfCanary);
        var samples = _options.GoldenSamples.Count > 0
            ? _options.GoldenSamples
            : candidate.SampleFacts is not null ? [candidate.SampleFacts]
            : current.SampleFacts is not null ? [current.SampleFacts]
            : [new Dictionary<string, object?>()];

        double worst = 1.0;
        var diffs = new List<string>();
        bool rasterUsed = rasterizer is not null;
        for (int s = 0; s < samples.Count; s++)
        {
            var facts = samples[s];
            byte[] oldPdf = (await renderer.RenderAsync(current.Html, facts,
                new PdfTemplateRenderOptions { MissingMode = PdfBindingMissingMode.Lenient },
                cancellationToken)).Pdf;
            byte[] newPdf = (await renderer.RenderAsync(candidate.Html, facts,
                new PdfTemplateRenderOptions { MissingMode = PdfBindingMissingMode.Lenient },
                cancellationToken)).Pdf;

            double score;
            if (rasterizer is not null)
            {
                var a = await rasterizer.RasterizeFirstPageAsync(oldPdf, cancellationToken);
                var b = await rasterizer.RasterizeFirstPageAsync(newPdf, cancellationToken);
                if (a.Width != b.Width || a.Height != b.Height)
                {
                    score = 0;
                    diffs.Add($"sample {s}: page geometry changed {a.Width}x{a.Height} -> {b.Width}x{b.Height}");
                }
                else score = SsimScorer.Compare(a.Rgb, b.Rgb, a.Width, a.Height);
            }
            else
            {
                score = await StructuralScore(oldPdf, newPdf, s, diffs, cancellationToken);
            }
            worst = Math.Min(worst, score);
            if (score < _options.Threshold)
                diffs.Add($"sample {s}: similarity {score:F4} < threshold {_options.Threshold:F4}");
        }
        bool passed = worst >= _options.Threshold;
        return new PdfCanaryReport(passed, worst, _options.Threshold,
            passed ? $"Canary passed ({worst:F4} >= {_options.Threshold:F4}, {(rasterUsed ? "SSIM" : "structural")})."
                   : $"Canary failed ({worst:F4} < {_options.Threshold:F4}, {(rasterUsed ? "SSIM" : "structural")}); approval required.",
            diffs, rasterUsed);
    }

    private static async Task<double> StructuralScore(
        byte[] oldPdf, byte[] newPdf, int sample, List<string> diffs, CancellationToken ct)
    {
        var oldInfo = PdfManipulator.Inspect(oldPdf);
        var newInfo = PdfManipulator.Inspect(newPdf);
        if (oldInfo.PageCount != newInfo.PageCount)
        {
            diffs.Add($"sample {sample}: page count {oldInfo.PageCount} -> {newInfo.PageCount}");
            return 0;
        }
        string oldText = string.Join("\n", await PdfManipulator.ExtractTextAsync(oldPdf, null, ct));
        string newText = string.Join("\n", await PdfManipulator.ExtractTextAsync(newPdf, null, ct));
        double textSim = Similarity(oldText, newText);
        double sizeSim = 1.0 - Math.Min(1.0,
            Math.Abs(oldPdf.Length - newPdf.Length) / (double)Math.Max(oldPdf.Length, newPdf.Length));
        return 0.85 * textSim + 0.15 * sizeSim;
    }

    private static double Similarity(string a, string b)
    {
        if (a == b) return 1;
        if (a.Length == 0 || b.Length == 0) return 0;
        var wa = a.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var wb = b.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        int inter = wa.Intersect(wb).Count();
        int union = wa.Union(wb).Count();
        return union == 0 ? 1 : (double)inter / union;
    }
}
