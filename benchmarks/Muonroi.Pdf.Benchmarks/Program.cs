using BenchmarkDotNet.Running;
using Muonroi.Pdf.Benchmarks;

if (args.FirstOrDefault() is "--print-load" or "--print-batch" or "--print-soak" or "--print-pages")
{
    var bench = new PdfRenderBenchmarks();
    bench.Setup();
    try
    {
        return Environment.GetEnvironmentVariable("PDF_LANDSCAPE") == "1"
            ? await PrintWorkload.RunAsync(args, bench.RenderLandscapeAsync)
            : await PrintWorkload.RunAsync(args, bench.RenderPrintAsync);
    }
    finally
    {
        bench.Cleanup();
    }
}

BenchmarkRunner.Run<PdfRenderBenchmarks>(args: args);
return 0;
