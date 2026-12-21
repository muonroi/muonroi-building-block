// AOT-03 smoke test: renders a minimal HTML document to PDF using the standalone Muonroi.Pdf engine
// with zero third-party dependencies and zero non-Pdf Muonroi dependencies.

try
{
    var pdfService = Muonroi.Pdf.MPdf.Create(fontResolver: new AotFontResolver());

    const string html =
        "<!DOCTYPE html><html><head><style>" +
        "@font-face{font-family:serif;src:url('sample.ttf');}" +
        "</style></head><body><h1>AOT Sample</h1><p>Hello from NativeAOT.</p></body></html>";
    var outputPath = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "aot-sample-output.pdf");

    await using FileStream output = File.OpenWrite(outputPath);
    PdfRenderResult result = await pdfService.RenderAsync(html, output, new PdfRenderOptions());
    Console.WriteLine($"OK: {result.PageCount}p {result.ByteCount}b -> {outputPath}");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"AOT render FAILED: {ex}");
    return 1;
}

internal sealed class AotFontResolver : IFontResolver
{
    private const string ResourceName = "Muonroi.Pdf.AotSample.SampleFont.ttf";
    private static readonly byte[] FontBytes = LoadFont();

    private static byte[] LoadFont()
    {
        using Stream stream = typeof(AotFontResolver).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded font resource not found: {ResourceName}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    public ValueTask<ReadOnlyMemory<byte>?> ResolveAsync(
        FontRequest request, CancellationToken cancellationToken = default)
        => new(new ReadOnlyMemory<byte>(FontBytes));
}
