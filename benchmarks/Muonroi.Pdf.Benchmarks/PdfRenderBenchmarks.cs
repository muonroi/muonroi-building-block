using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Benchmarks.Generated;
using Muonroi.Pdf.Extensions;

namespace Muonroi.Pdf.Benchmarks;

/// <summary>
/// BenchmarkDotNet harness for the Muonroi.Pdf engine.
///
/// ALLOC-01 baseline: captures RuntimeFactory Allocated column before any allocation optimisation.
/// SC4: ≥30% allocation reduction in Wave 3 must be measured against this baseline.
/// SC2: ≥3× warm throughput measured by comparing RuntimeFactory vs future SourceGenerated paths.
/// </summary>
[MemoryDiagnoser]
[SimpleJob]
[RankColumn]
public class PdfRenderBenchmarks
{
    private IMPdfService _service = null!;
    private ServiceProvider _serviceProvider = null!;
    private string _html50kb = null!;
    private IMPdfRenderer<InvoiceBenchModel> _sgRenderer = null!;
    private InvoiceBenchModel _invoiceModel = null!;

    [GlobalSetup]
    public void Setup()
    {
        // Build in-memory configuration with all required PdfConfigs limits.
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PdfConfigs:Limits:MaxHtmlBytes"] = Environment.GetEnvironmentVariable("PdfConfigs__Limits__MaxHtmlBytes") ?? "8388608",
                ["PdfConfigs:Limits:MaxDomDepth"] = "256",
                ["PdfConfigs:Limits:MaxElementCount"] = Environment.GetEnvironmentVariable("PdfConfigs__Limits__MaxElementCount") ?? "100000",
                ["PdfConfigs:Limits:MaxImagePixels"] = "25000000",
                ["PdfConfigs:Limits:MaxPages"] = Environment.GetEnvironmentVariable("PdfConfigs__Limits__MaxPages") ?? "1000",
                ["PdfConfigs:Limits:MaxRenderDurationMs"] = Environment.GetEnvironmentVariable("PdfConfigs__Limits__MaxRenderDurationMs") ?? "15000",
                ["PdfConfigs:Limits:MaxFontFiles"] = "32",
                ["PdfConfigs:Policy:UseConfiguredDocumentLimits"] =
                    Environment.GetEnvironmentVariable("PdfConfigs__Policy__UseConfiguredDocumentLimits") ?? "false",
            })
            .Build();

        var services = new ServiceCollection();

        // Register IConfiguration so BindConfiguration() can resolve it.
        services.AddSingleton(configuration);

        // Register the full PDF engine pipeline.
        services.AddPdf(configuration);

        // SC2: register the SG-emitted strongly-typed renderer (template inlined at compile time).
        services.AddPdfRendererInvoiceBenchModel();

        _serviceProvider = services.BuildServiceProvider();
        _service = _serviceProvider.GetRequiredService<IMPdfService>();
        _sgRenderer = _serviceProvider.GetRequiredService<IMPdfRenderer<InvoiceBenchModel>>();
        _invoiceModel = new InvoiceBenchModel();

        // Load the reference 50 KB HTML template.
        // File is copied to output directory via <Content CopyToOutputDirectory="Always">.
        string templatePath = Path.Combine(AppContext.BaseDirectory, "reference-50kb.html");
        _html50kb = File.ReadAllText(templatePath);
    }

    /// <summary>
    /// ALLOC-01 baseline: runtime renderer factory path (v0.1 — no allocation optimisation).
    /// This is the "before" snapshot. Wave 3 (Plan 05) optimisations must reduce Allocated ≥30%.
    /// </summary>
    [Benchmark(Baseline = true)]
    public async Task RuntimeFactory()
    {
        using var ms = new System.IO.MemoryStream();
        await _service.RenderAsync(_html50kb, ms, new PdfRenderOptions());
    }

    /// <summary>
    /// SC2: the SG-generated renderer. The template HTML is inlined as a compile-time interpolated
    /// string — no runtime resource load and no token substitution — so this measures the warm
    /// (precompiled) renderer against the cold <see cref="RuntimeFactory"/> path. Note the SG slot
    /// renders the strongly-typed invoice template; the baseline renders the 50 KB stress template,
    /// so the ratio reflects both the inlining win and the smaller realistic payload.
    /// </summary>
    [Benchmark]
    public async Task SourceGenerated()
    {
        using var ms = new System.IO.MemoryStream();
        await _sgRenderer.RenderAsync(_invoiceModel, ms);
    }

    internal async Task<byte[]> RenderPrintAsync(string html)
        => (await _service.RenderToBytesAsync(html, new PdfRenderOptions())).Item1;

    internal async Task<byte[]> RenderLandscapeAsync(string html)
        => (await _service.RenderToBytesAsync(html, new PdfRenderOptions { Orientation = PdfOrientation.Landscape })).Item1;

    [GlobalCleanup]
    public void Cleanup()
    {
        (_serviceProvider as IDisposable)?.Dispose();
    }
}
