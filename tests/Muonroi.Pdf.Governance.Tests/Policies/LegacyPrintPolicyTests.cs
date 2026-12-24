using Microsoft.Extensions.Options;
using NSubstitute;

namespace Muonroi.Pdf.Governance.Tests.Policies;

public sealed class LegacyPrintPolicyTests
{
    private static async Task<IStyledDocument> ParseAndCascadeAsync(string html)
    {
        var parser = new AngleSharpHtmlParser();
        IParsedDocument parsed = await parser.ParseAsync(html).ConfigureAwait(false);
        var cascade = new AngleSharpCascadeEngine();
        return await cascade.CascadeAsync(parsed, null).ConfigureAwait(false);
    }

    private static LegacyPrintPolicy CreatePolicy(bool softDegrade = false, bool allowModernLayout = false) =>
        new(Options.Create(new PdfConfigs
        {
            Policy = new PdfPolicySettings
            {
                SoftDegradeUnknownDisplay = softDegrade,
                AllowModernLayout = allowModernLayout
            }
        }));

    [Fact]
    public void ConstructorsAndProperties_DefaultAndNullOptions()
    {
        var defaultPolicy = new LegacyPrintPolicy();
        defaultPolicy.Id.Should().Be("legacy-print-v1");
        defaultPolicy.Limits.Should().Be(PdfPolicyLimits.Strict);

        var nullOptionsPolicy = new LegacyPrintPolicy(null!);
        nullOptionsPolicy.Id.Should().Be("legacy-print-v1");
        nullOptionsPolicy.Limits.Should().Be(PdfPolicyLimits.Strict);
    }

    [Fact]
    public async Task ValidateAsync_NonAngleSharpContext_LimitsChecked()
    {
        IPdfDocumentContext okCtx = Substitute.For<IPdfDocumentContext>();
        okCtx.ElementCount.Returns(5);
        okCtx.MaxDepth.Returns(3);
        okCtx.SourceHtmlBytes.Returns(100);

        var policy = new LegacyPrintPolicy();
        PolicyValidationResult ok = await policy.ValidateAsync(okCtx).ConfigureAwait(false);
        ok.Should().Be(PolicyValidationResult.Ok);

        IPdfDocumentContext overCtx = Substitute.For<IPdfDocumentContext>();
        overCtx.ElementCount.Returns(PdfPolicyLimits.Strict.MaxElementCount + 1);
        overCtx.MaxDepth.Returns(PdfPolicyLimits.Strict.MaxDomDepth + 1);
        overCtx.SourceHtmlBytes.Returns(PdfPolicyLimits.Strict.MaxHtmlBytes + 1);

        PolicyValidationResult over = await policy.ValidateAsync(overCtx).ConfigureAwait(false);
        over.Accepted.Should().BeFalse();
        over.Violations.Should().Contain(v => v.RuleId == "limit.max-element-count");
        over.Violations.Should().Contain(v => v.RuleId == "limit.max-dom-depth");
        over.Violations.Should().Contain(v => v.RuleId == "limit.max-html-bytes");
    }

    [Fact]
    public async Task ValidateAsync_AllowsFloatAbsoluteAndBorderCollapse()
    {
        const string html = """
            <html><head><style>
              .f { float: left; }
              .r { float: right; }
              .a { position: absolute; }
              table { border-collapse: collapse; }
            </style></head><body>
              <div class="f"></div><div class="r"></div><div class="a"></div>
              <table><tr><td>x</td></tr></table>
            </body></html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        var policy = new LegacyPrintPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeTrue();
        result.Violations.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateAsync_Pass1AndPass3_ImportsKeyframesTransitionsScriptAndLinks()
    {
        const string html = """
            <html><head><style>
              @import "http://evil.example/a.css";
              @import "https://evil.example/b.css";
              @import "//evil.example/c.css";
              @import "local.css";
              @keyframes fade { from { opacity: 0; } to { opacity: 1; } }
              div { transition: color 0.3s; }
            </style></head><body>
              <div>x</div>
              <script>alert(1)</script>
              <script>alert(2)</script>
              <a>none</a>
              <a href="">empty</a>
              <a href="rel/page">rel</a>
              <a href="http://ok.example">http</a>
              <a href="https://ok.example">https</a>
              <a href="mailto:a@b.com">mail</a>
              <a href="javascript:void(0)">js</a>
              <a href="file:///c:/secret">file</a>
            </body></html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        var policy = new LegacyPrintPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        result.Violations.Count(v => v.RuleId == "forbidden.import.external").Should().Be(3);
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.css-animation");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.css-transition");
        result.Violations.Count(v => v.RuleId == "forbidden.script-element").Should().Be(1);
        result.Violations.Count(v => v.RuleId == "forbidden.link.scheme").Should().Be(2);
    }

    [Fact]
    public async Task ValidateAsync_StrictMode_BlocksFlexGridFixedSticky()
    {
        const string html = """
            <html><head><style>
              .f1 { display: flex; }
              .f2 { display: inline-flex; }
              .g1 { display: grid; }
              .g2 { display: inline-grid; }
              .pf { position: fixed; }
              .ps { position: sticky; }
            </style></head><body>
              <div class="f1"></div><div class="f2"></div>
              <div class="g1"></div><div class="g2"></div>
              <div class="pf"></div><div class="ps"></div>
            </body></html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        var policy = new LegacyPrintPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.display.flex" && v.RejectedValue == "flex");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.display.flex" && v.RejectedValue == "inline-flex");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.display.grid" && v.RejectedValue == "grid");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.display.grid" && v.RejectedValue == "inline-grid");
        // Print repeats position:fixed boxes on every page, as wkhtmltopdf does.
        result.Violations.Should().NotContain(v => v.RuleId == "forbidden.position.fixed");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.position.sticky");
    }

    [Fact]
    public async Task ValidateAsync_SoftDegradeMode_DowngradesFlexGridAndAggregatesSubProperties()
    {
        const string html = """
            <html><head><style>
              .f1 { display: flex; flex-grow: 1; justify-content: center; gap: 8px; }
              .f2 { display: inline-flex; align-items: center; }
              .g1 { display: grid; grid-template-columns: 1fr 1fr; grid-column: 1; }
              .g2 { display: inline-grid; grid-row: 1; }
            </style></head><body>
              <div class="f1"></div><div class="f2"></div>
              <div class="g1"></div><div class="g2"></div>
            </body></html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        LegacyPrintPolicy policy = CreatePolicy(softDegrade: true, allowModernLayout: false);
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeTrue();
        result.Violations.Should().OnlyContain(v => v.Severity == PolicySeverity.Warning);
        result.Violations.Should().Contain(v => v.RuleId == "soft-degrade.display.flex");
        result.Violations.Should().Contain(v => v.RuleId == "soft-degrade.display.grid");
        // Sub-property warnings are aggregated to at most 1 each per page
        result.Violations.Count(v => v.RuleId == "soft-degrade.flex-subproperty").Should().BeLessThanOrEqualTo(1);
        result.Violations.Count(v => v.RuleId == "soft-degrade.grid-subproperty").Should().BeLessThanOrEqualTo(1);
    }

    [Fact]
    public async Task ValidateAsync_SoftDegradeMode_WithHardError_StillRejects()
    {
        const string html = """
            <html><head><style>
              .f { display: flex; position: sticky; }
            </style></head><body><div class="f"></div></body></html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        LegacyPrintPolicy policy = CreatePolicy(softDegrade: true, allowModernLayout: false);
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        result.Violations.Should().Contain(v => v.RuleId == "soft-degrade.display.flex" && v.Severity == PolicySeverity.Warning);
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.position.sticky" && v.Severity == PolicySeverity.Error);
    }

    [Fact]
    public async Task ValidateAsync_AllowModernLayout_AcceptsFlexGridAndSubPropertiesWithoutWarnings()
    {
        const string html = """
            <html><head><style>
              .f { display: flex; flex-grow: 1; justify-content: space-between; }
              .g { display: grid; grid-template-columns: 1fr 2fr; }
            </style></head><body><div class="f"></div><div class="g"></div></body></html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        LegacyPrintPolicy policy = CreatePolicy(softDegrade: true, allowModernLayout: true);
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeTrue();
        result.Violations.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateAsync_Transforms_AllowedAffineVsForbiddenNonAffine()
    {
        // Allowed affine transforms with various CSS units
        const string okHtml = """
            <html><head><style>
              .t1 { transform: translate(10px, 20px); }
              .t2 { transform: translateX(5%) translateY(-10px); }
              .t3 { transform: scale(1.5) scaleX(2) scaleY(0.5); }
              .t4 { transform: rotate(45deg); }
              .t5 { transform: rotate(0.5turn); }
              .t6 { transform: rotate(1rad); }
              .t7 { transform: rotate(100grad); }
              .t8 { transform: skew(10deg, 5deg) skewX(5deg) skewY(5deg); }
              .t9 { transform: matrix(1, 0, 0, 1, 10, 20); }
            </style></head><body>
              <div class="t1"></div><div class="t2"></div><div class="t3"></div>
              <div class="t4"></div><div class="t5"></div><div class="t6"></div>
              <div class="t7"></div><div class="t8"></div><div class="t9"></div>
            </body></html>
            """;

        IStyledDocument okDoc = await ParseAndCascadeAsync(okHtml).ConfigureAwait(false);
        var policy = new LegacyPrintPolicy();
        PolicyValidationResult okRes = await policy.ValidateAsync((IPdfDocumentContext)okDoc).ConfigureAwait(false);
        okRes.Accepted.Should().BeTrue();

        // Forbidden transforms (perspective, rotate3d, inline fallback when GetComputedStyle fails on em/%/translate)
        const string badHtml = """
            <html><head><style>
              .p1 { transform: perspective(500px); }
              .p2 { font-size: 1.5em; transform: rotate3d(1, 0, 0, 45deg); }
            </style></head><body>
              <div class="p1"></div>
              <div class="p2"></div>
              <div style="font-size: 1.5em; width: 50%; baddecl; transform: perspective(200px); background: conic-gradient(red, blue);">inline1</div>
              <div style="font-size: 2em; transform: translate(abc); background-image: repeating-linear-gradient(red, blue);">inline2</div>
              <div style="font-size: 2em; transform: bogus-no-parens;">inline3</div>
              <div style="font-size: 2em; transform: rotate();">inline4</div>
            </body></html>
            """;

        IStyledDocument badDoc = await ParseAndCascadeAsync(badHtml).ConfigureAwait(false);
        PolicyValidationResult badRes = await policy.ValidateAsync((IPdfDocumentContext)badDoc).ConfigureAwait(false);

        badRes.Accepted.Should().BeFalse();
        badRes.Violations.Should().Contain(v => v.RuleId == "forbidden.transform.geometric");
        badRes.Violations.Should().Contain(v => v.RuleId == "forbidden.background.gradient");
    }

    [Fact]
    public async Task ValidateAsync_Gradients_AllowsLinearAndRadial_BlocksConicAndRepeating()
    {
        const string okHtml = """
            <html><head><style>
              .g1 { background: linear-gradient(to right, red, blue); }
              .g2 { background-image: radial-gradient(circle, red, blue); }
            </style></head><body><div class="g1"></div><div class="g2"></div></body></html>
            """;

        IStyledDocument okDoc = await ParseAndCascadeAsync(okHtml).ConfigureAwait(false);
        var policy = new LegacyPrintPolicy();
        PolicyValidationResult okRes = await policy.ValidateAsync((IPdfDocumentContext)okDoc).ConfigureAwait(false);
        okRes.Accepted.Should().BeTrue();

        const string badHtml = """
            <html><head><style>
              .b1 { background: repeating-linear-gradient(45deg, red, blue 10px); }
              .b2 { background-image: repeating-radial-gradient(circle, red, blue 10px); }
              .b3 { font-size: 1.5em; background: conic-gradient(red, blue); }
            </style></head><body><div class="b1"></div><div class="b2"></div><div class="b3"></div></body></html>
            """;

        IStyledDocument badDoc = await ParseAndCascadeAsync(badHtml).ConfigureAwait(false);
        PolicyValidationResult badRes = await policy.ValidateAsync((IPdfDocumentContext)badDoc).ConfigureAwait(false);
        badRes.Accepted.Should().BeFalse();
        badRes.Violations.Should().Contain(v => v.RuleId == "forbidden.background.gradient");
    }
}
