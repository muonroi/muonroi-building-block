using Muonroi.Pdf.Enterprise;
using Muonroi.Pdf.Enterprise.Designer;
using Muonroi.Pdf.Enterprise.Quality;
using Muonroi.Pdf.Enterprise.Registry;

namespace Muonroi.Pdf.Tests.Enterprise;

public sealed class DesignerTests
{
    private sealed class Gate(params string[] allowed) : IFeatureGate
    {
        public bool IsEnabled(string key) => allowed.Contains(key);
        public void EnsureFeatureOrThrow(string key)
        {
            if (!IsEnabled(key)) throw new FeatureNotLicensedException(key);
        }
    }

    private static PdfTemplateRenderer Renderer(params string[] allowed) =>
        new(MPdf.Create(c => c.Policy.AllowModernLayout = true),
            allowed.Length == 0
                ? AlwaysAllowFeatureGate.Instance
                : new Gate(allowed));

    private static Dictionary<string, object?> InvoiceFacts() => new()
    {
        ["customer"] = new Dictionary<string, object?> { ["name"] = "Nguyễn Văn Đức" },
        ["tier"] = "vip",
        ["total"] = 1234567m,
        ["issued"] = "2026-12-29",
        ["items"] = new List<object?>
        {
            new Dictionary<string, object?> { ["name"] = "Sản phẩm A", ["amount"] = 100000m },
            new Dictionary<string, object?> { ["name"] = "Sản phẩm B", ["amount"] = 200000m },
        },
    };

    private const string InvoiceTemplate = """
        <html><body><h1>Hóa đơn {{customer.name}}</h1>
        {{#if tier == 'vip'}}<p>Khách VIP</p>{{else}}<p>Khách thường</p>{{/if}}
        <table>{{#each items}}<tr><td>{{@index}}</td><td>{{this.name}}</td><td>{{this.amount | money}}</td></tr>{{/each}}</table>
        <p>Ngày {{issued | date}} — Tổng {{total | money}}</p></body></html>
        """;

    [Fact]
    public async Task Render_InvoiceTemplate_BindsFactsAndFormatsMoneyViVn()
    {
        var result = await Renderer().RenderAsync(InvoiceTemplate, InvoiceFacts(),
            new PdfTemplateRenderOptions { TemplateId = "invoice", TemplateVersion = "1.0.0", TraceId = "trace-1" });
        result.Pdf.Length.Should().BeGreaterThan(1000);
        result.BoundHtml.Should().Contain("Nguyễn Văn Đức");
        result.BoundHtml.Should().Contain("Khách VIP");
        result.BoundHtml.Should().Contain("1.234.567 ₫");
        result.BoundHtml.Should().Contain("29/12/2026");
        result.BoundHtml.Should().Contain("Sản phẩm B");
    }

    [Fact]
    public void Bind_EscapesHtmlByDefault_RawIsExplicit()
    {
        var facts = new Dictionary<string, object?> { ["name"] = "<script>alert(1)</script>" };
        PdfTemplateBinding.Bind("<p>{{name}}</p>", facts).Html
            .Should().Contain("&lt;script&gt;").And.NotContain("<script>");
        PdfTemplateBinding.Bind("<p>{{{name}}}</p>", facts).Html
            .Should().Contain("<script>");
    }

    [Fact]
    public void Bind_MissingFact_StrictThrows_LenientDiagnoses()
    {
        var facts = new Dictionary<string, object?>();
        Action act = () => PdfTemplateBinding.Bind("<p>{{nope}}</p>", facts);
        act.Should().Throw<PdfTemplateBindingException>();
        var lenient = PdfTemplateBinding.Bind("<p>{{nope}}</p>", facts, PdfBindingMissingMode.Lenient);
        lenient.Diagnostics.Should().ContainSingle(d => d.Code == "binding.missing-fact");
        PdfTemplateBinding.Bind("<p>{{nope | default:'—'}}</p>", facts).Html.Should().Contain("—");
    }

    [Fact]
    public void Bind_LoopCapExceeded_Throws()
    {
        var facts = new Dictionary<string, object?>
        { ["items"] = Enumerable.Range(0, 100).Cast<object?>().ToList() };
        Action act = () => PdfTemplateBinding.Bind("{{#each items}}x{{/each}}", facts,
            limits: new PdfBindingLimits { MaxLoopIterations = 10 });
        act.Should().Throw<PdfTemplateBindingException>();
    }

    [Fact]
    public void ExtractSchema_ListsFactsFormattersAndRequired()
    {
        var schema = PdfTemplateBinding.ExtractSchema(InvoiceTemplate);
        schema.Facts.Select(f => f.Path).Should().Contain(["customer.name", "items", "total", "tier"]);
        schema.Facts.Single(f => f.Path == "total").Formatters.Should().Contain("money");
        schema.Facts.Single(f => f.Path == "tier").Required.Should().BeFalse();
    }

    [Fact]
    public async Task Render_ScriptInTemplate_RejectedByStrictPolicy()
    {
        Func<Task> act = async () => await Renderer().RenderAsync(
            "<html><body><script>alert(1)</script><p>{{total}}</p></body></html>", InvoiceFacts());
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task Render_WithoutDesignerLicense_Denied()
    {
        Func<Task> act = async () => await Renderer(CapabilityKeys.PdfRegistry)
            .RenderAsync(InvoiceTemplate, InvoiceFacts());
        await act.Should().ThrowAsync<FeatureNotLicensedException>();
    }

    [Fact]
    public async Task Render_EmbedTraceJson_AttachesAndStampsMetadata()
    {
        var result = await Renderer().RenderAsync(InvoiceTemplate, InvoiceFacts(),
            new PdfTemplateRenderOptions
            {
                TemplateId = "invoice", TemplateVersion = "2.0.0",
                WorkflowId = "wf-1", TraceId = "trace-9", EmbedTraceJson = true,
            });
        string raw = System.Text.Encoding.Latin1.GetString(result.Pdf);
        raw.Should().Contain("muonroi-trace.json");
        raw.Should().Contain("muonroi-template:invoice@2.0.0");
    }

    [Fact]
    public async Task Lifecycle_DraftPublishResolvePinRollback_Audit()
    {
        var store = new InMemoryPdfTemplateStore();
        var lifecycle = new PdfTemplateLifecycle(store, AlwaysAllowFeatureGate.Instance);
        await lifecycle.SaveDraftAsync("shop1", "invoice", "1.0.0", "Hóa đơn", "invoice",
            "<html><body>v1 {{total}}</body></html>", "clara", sampleFacts: InvoiceFacts());
        await lifecycle.PublishAsync("shop1", "invoice", "1.0.0", "clara");
        await lifecycle.SaveDraftAsync("shop1", "invoice", "2.0.0", "Hóa đơn", "invoice",
            "<html><body>v2 {{total}}</body></html>", "clara");
        await lifecycle.PublishAsync("shop1", "invoice", "2.0.0", "clara");

        (await lifecycle.ResolveAsync("shop1", "invoice"))!.Version.Should().Be("2.0.0");
        (await lifecycle.ResolveAsync("shop1", "invoice", "1.0.0"))!.Version.Should().Be("1.0.0");
        (await lifecycle.ResolveAsync("other", "invoice")).Should().BeNull();

        await lifecycle.RollbackAsync("shop1", "invoice", "1.0.0", "clara");
        (await lifecycle.ResolveAsync("shop1", "invoice"))!.Version.Should().Be("1.0.0");
        var audit = await lifecycle.AuditAsync("shop1", "invoice");
        audit.Select(a => a.Action).Should().Contain(["draft", "publish"]);

        var registry = new ManagedPdfTemplateRegistry(store, "shop1");
        (await registry.LookupAsync("invoice"))!.LatestVersion.Should().Be("1.0.0");
        (await registry.ResolveAsync("invoice", "latest"))!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task Lifecycle_WithoutRegistryLicense_Denied()
    {
        var lifecycle = new PdfTemplateLifecycle(
            new InMemoryPdfTemplateStore(), new Gate(CapabilityKeys.PdfDesigner));
        Func<Task> act = async () => await lifecycle.SaveDraftAsync(
            "t", "invoice", "1", "n", "invoice", "<html/>", "a");
        await act.Should().ThrowAsync<FeatureNotLicensedException>();
    }

    [Fact]
    public async Task Canary_IdenticalTemplate_Passes_DrasticChange_Blocks()
    {
        var store = new InMemoryPdfTemplateStore();
        var canary = new PdfCanaryPublishGate(Renderer(), AlwaysAllowFeatureGate.Instance,
            new PdfCanaryOptions { Threshold = 0.98 });
        var lifecycle = new PdfTemplateLifecycle(store, AlwaysAllowFeatureGate.Instance, canary);
        await lifecycle.SaveDraftAsync("s", "invoice", "1", "n", "invoice",
            InvoiceTemplate, "a", sampleFacts: InvoiceFacts());
        await lifecycle.PublishAsync("s", "invoice", "1", "a");
        await lifecycle.SaveDraftAsync("s", "invoice", "2", "n", "invoice",
            InvoiceTemplate, "a", sampleFacts: InvoiceFacts());
        await lifecycle.PublishAsync("s", "invoice", "2", "a"); // identical -> pass

        await lifecycle.SaveDraftAsync("s", "invoice", "3", "n", "invoice",
            "<html><body><h1>Hoàn toàn khác</h1><p>Nội dung mới không liên quan</p></body></html>",
            "a", sampleFacts: InvoiceFacts());
        Func<Task> act = async () => await lifecycle.PublishAsync("s", "invoice", "3", "a");
        await act.Should().ThrowAsync<PdfCanaryBlockedException>();
        // approval overrides
        await lifecycle.PublishAsync("s", "invoice", "3", "a", approvedDespiteCanary: true);
        (await lifecycle.ResolveAsync("s", "invoice"))!.Version.Should().Be("3");
    }

    [Fact]
    public async Task FileStore_RoundTrips()
    {
        string dir = Path.Combine(Path.GetTempPath(), "muonroi-designer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FilePdfTemplateStore(dir);
            var lifecycle = new PdfTemplateLifecycle(store, AlwaysAllowFeatureGate.Instance);
            await lifecycle.SaveDraftAsync("shop", "invoice", "1.0.0", "n", "invoice",
                InvoiceTemplate, "clara");
            await lifecycle.PublishAsync("shop", "invoice", "1.0.0", "clara");
            var reopened = new PdfTemplateLifecycle(
                new FilePdfTemplateStore(dir), AlwaysAllowFeatureGate.Instance);
            (await reopened.ResolveAsync("shop", "invoice"))!.Html.Should().Contain("Hóa đơn");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
