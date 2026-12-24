using BenchmarkDotNet.Running;
using Muonroi.Pdf.Benchmarks;

if (args.FirstOrDefault() == "--print-load")
{
    var bench = new PdfRenderBenchmarks();
    bench.Setup();
    try
    {
        return await PrintWorkload.RunAsync(args, bench.RenderPrintAsync);
    }
    finally
    {
        bench.Cleanup();
    }
}

BenchmarkRunner.Run<PdfRenderBenchmarks>(args: args);
return 0;
