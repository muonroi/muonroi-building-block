namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// Standalone architecture guard: guarantees that the OSS PDF core packages
/// (<c>Muonroi.Pdf</c>, <c>Muonroi.Pdf.Governance</c>, <c>Muonroi.Pdf.Abstractions</c>)
/// carry ZERO third-party dependencies and ZERO non-Pdf Muonroi ecosystem dependencies,
/// and that the zero-DI <see cref="MPdf"/> direct factory works out of the box.
/// </summary>
public sealed class StandaloneBoundaryTests
{
    private static readonly Assembly PdfAssembly = typeof(PdfServiceCollectionExtensions).Assembly;
    private static readonly Assembly GovernanceAssembly = typeof(OwnedHtmlParser).Assembly;
    private static readonly Assembly AbstractionsAssembly = typeof(IMPdfService).Assembly;

    private static bool IsAllowedStandaloneReference(string name) =>
        name.Equals("System.Runtime", StringComparison.Ordinal) ||
        name.StartsWith("System.", StringComparison.Ordinal) ||
        name.Equals("netstandard", StringComparison.Ordinal) ||
        name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) ||
        name.StartsWith("Muonroi.Pdf.", StringComparison.Ordinal);

    [Fact]
    public void OssPdfCore_HasZeroThirdPartyAndZeroNonPdfMuonroiReferences()
    {
        foreach (Assembly asm in new[] { PdfAssembly, GovernanceAssembly, AbstractionsAssembly })
        {
            string[] disallowed = asm.GetReferencedAssemblies()
                .Select(a => a.Name ?? string.Empty)
                .Where(n => !IsAllowedStandaloneReference(n))
                .ToArray();

            disallowed.Should().BeEmpty(
                $"standalone OSS assembly '{asm.GetName().Name}' must only reference .NET BCL, " +
                $"Microsoft.Extensions.*, and Muonroi.Pdf.* — found: [{string.Join(", ", disallowed)}]");
        }
    }

    [Fact]
    public async Task MPdfDirectFactory_RendersHtmlToValidPdf_WithoutDiContainer()
    {
        const string html = "<html><body><h1>Standalone PDF</h1><p>Xin chào tiếng Việt — 0 dependencies!</p></body></html>";

        (byte[] bytes, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(html);

        meta.PageCount.Should().Be(1);
        bytes.Length.Should().BeGreaterThan(100);
        Encoding.Latin1.GetString(bytes, 0, 5).Should().Be("%PDF-");
    }

    [Fact]
    public async Task AddPdfWithoutConfiguration_ResolvesAndRenders()
    {
        var services = new ServiceCollection();
        services.AddPdf(cfg => cfg.Policy.AllowModernLayout = true);

        using ServiceProvider sp = services.BuildServiceProvider();
        var pdf = sp.GetRequiredService<IMPdfService>();

        (byte[] bytes, PdfRenderResult meta) = await pdf.RenderToBytesAsync(
            "<div style='display:flex;gap:8px'><div>A</div><div>B</div></div>",
            new PdfRenderOptions());

        meta.PageCount.Should().Be(1);
        Encoding.Latin1.GetString(bytes, 0, 5).Should().Be("%PDF-");
    }
}
