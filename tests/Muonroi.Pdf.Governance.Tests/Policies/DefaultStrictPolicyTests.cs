using NSubstitute;

namespace Muonroi.Pdf.Governance.Tests.Policies;

public sealed class DefaultStrictPolicyTests
{
    private static async Task<IStyledDocument> ParseAndCascadeAsync(string html)
    {
        var parser = new AngleSharpHtmlParser();
        IParsedDocument parsed = await parser.ParseAsync(html).ConfigureAwait(false);

        var cascade = new AngleSharpCascadeEngine();
        return await cascade.CascadeAsync(parsed, null).ConfigureAwait(false);
    }

    [Fact]
    public void Properties_ReturnExpectedIdAndStrictLimits()
    {
        var policy = new DefaultStrictPolicy();

        policy.Id.Should().Be("default-strict-v1");
        policy.Limits.Should().Be(PdfPolicyLimits.Strict);
    }

    [Fact]
    public async Task ValidateAsync_NonAngleSharpContextWithinLimits_ReturnsOk()
    {
        IPdfDocumentContext ctx = Substitute.For<IPdfDocumentContext>();
        ctx.ElementCount.Returns(10);
        ctx.MaxDepth.Returns(5);
        ctx.SourceHtmlBytes.Returns(100);

        var policy = new DefaultStrictPolicy();
        PolicyValidationResult result = await policy.ValidateAsync(ctx).ConfigureAwait(false);

        result.Should().Be(PolicyValidationResult.Ok);
        result.Accepted.Should().BeTrue();
        result.Violations.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidateAsync_ExceedingAllLimits_EmitsAllLimitViolations()
    {
        IPdfDocumentContext ctx = Substitute.For<IPdfDocumentContext>();
        ctx.ElementCount.Returns(PdfPolicyLimits.Strict.MaxElementCount + 1);
        ctx.MaxDepth.Returns(PdfPolicyLimits.Strict.MaxDomDepth + 1);
        ctx.SourceHtmlBytes.Returns(PdfPolicyLimits.Strict.MaxHtmlBytes + 1);

        var policy = new DefaultStrictPolicy();
        PolicyValidationResult result = await policy.ValidateAsync(ctx).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        result.Violations.Should().Contain(v => v.RuleId == "limit.max-element-count");
        result.Violations.Should().Contain(v => v.RuleId == "limit.max-dom-depth");
        result.Violations.Should().Contain(v => v.RuleId == "limit.max-html-bytes");
    }

    [Fact]
    public async Task DefaultStrictPolicy_BorderCollapseCollapse_EmitsPolicyViolation()
    {
        const string html = "<html><head><style>table { border-collapse: collapse; }</style></head><body><table><tr><td>cell</td></tr></table></body></html>";

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        var policy = new DefaultStrictPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        result.Violations.Should().Contain(v =>
            v.RuleId == "forbidden.border-collapse.collapse" &&
            v.SuggestedAlternative != null &&
            v.SuggestedAlternative.Contains("border-collapse:separate"));
    }

    [Fact]
    public async Task DefaultStrictPolicy_Pass1_ExternalImportsKeyframesAndTransitions()
    {
        const string css = """
            @import "http://evil.example/a.css";
            @import "https://evil.example/b.css";
            @import "//evil.example/c.css";
            @import "local-relative.css";
            @keyframes spin { from { opacity: 0; } to { opacity: 1; } }
            div { transition: opacity 0.2s ease; }
            """;
        IStyledDocument doc = await ParseAndCascadeAsync(
            $"<html><head><style>{css}</style></head><body><div>x</div></body></html>")
            .ConfigureAwait(false);

        var policy = new DefaultStrictPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        result.Violations.Count(v => v.RuleId == "forbidden.import.external").Should().Be(3);
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.css-animation");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.css-transition");
    }

    [Fact]
    public async Task DefaultStrictPolicy_Pass2_ForbiddenLayoutProperties()
    {
        const string css = """
            .f1 { display: flex; }
            .f2 { display: inline-flex; }
            .g1 { display: grid; }
            .g2 { display: inline-grid; }
            .fl { float: left; }
            .fr { float: right; }
            .pa { position: absolute; }
            .pf { position: fixed; }
            .ps { position: sticky; }
            .rel { font-size: 1.5em; width: 50%; display: flex; }
            """;
        const string html =
            $"<html><head><style>{css}</style></head><body>" +
            "<div class='f1'></div><div class='f2'></div>" +
            "<div class='g1'></div><div class='g2'></div>" +
            "<div class='fl'></div><div class='fr'></div>" +
            "<div class='pa'></div><div class='pf'></div><div class='ps'></div>" +
            "<div class='rel'></div>" +
            "</body></html>";

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        var policy = new DefaultStrictPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.display.flex" && v.RejectedValue == "flex");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.display.flex" && v.RejectedValue == "inline-flex");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.display.grid" && v.RejectedValue == "grid");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.display.grid" && v.RejectedValue == "inline-grid");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.float" && v.RejectedValue == "left");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.float" && v.RejectedValue == "right");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.position.absolute");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.position.fixed");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.position.sticky");
    }

    [Fact]
    public async Task DefaultStrictPolicy_Pass3_ScriptElementsAndLinkSchemes()
    {
        const string html = """
            <html><body>
              <script>alert(1)</script>
              <script>alert(2)</script>
              <a>no href</a>
              <a href="">empty</a>
              <a href="/relative/path">rel</a>
              <a href="http://example.com">http</a>
              <a href="https://example.com">https</a>
              <a href="mailto:test@example.com">mail</a>
              <a href="javascript:alert(1)">js</a>
              <a href="file:///etc/passwd">file</a>
            </body></html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        var policy = new DefaultStrictPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        // Only one script violation even with two <script> tags
        result.Violations.Count(v => v.RuleId == "forbidden.script-element").Should().Be(1);
        result.Violations.Count(v => v.RuleId == "forbidden.link.scheme").Should().Be(2);
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.link.scheme" && v.RejectedValue == "javascript:alert(1)");
        result.Violations.Should().Contain(v => v.RuleId == "forbidden.link.scheme" && v.RejectedValue == "file:///etc/passwd");
    }

    // C4 fail-loud: unsupported visual properties must produce a loud violation, not silent drop.

    [Fact]
    public async Task DefaultStrictPolicy_Filter_EmitsUnsupportedViolation()
    {
        const string html = "<html><head><style>div { filter: blur(2px); }</style></head><body><div>x</div></body></html>";

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        var policy = new DefaultStrictPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        result.Violations.Should().Contain(v => v.RuleId == "unsupported.filter");
    }

    [Fact]
    public async Task DefaultStrictPolicy_MixBlendMode_EmitsUnsupportedViolation()
    {
        const string html = "<html><head><style>div { mix-blend-mode: multiply; }</style></head><body><div>x</div></body></html>";

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        var policy = new DefaultStrictPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        result.Violations.Should().Contain(v => v.RuleId == "unsupported.mix-blend-mode");
    }

    [Fact]
    public async Task DefaultStrictPolicy_UnsupportedRawCss_InlineImportantKeywordsAndBoundaries()
    {
        const string html = """
            <html><head>
              <style>   </style>
              <style>
                .filter { color: red; }
                .x { my-filter: blur(1px); x_filter: blur(1px); a1filter: blur(1px); }
                .reset { filter: none; clip-path: initial; -webkit-clip-path: inherit; backdrop-filter: unset; mix-blend-mode: normal; }
                .reset2 { filter: revert; clip-path: ; }
                .real { backdrop-filter: blur(4px) !important; }
                .dup { backdrop-filter: blur(8px); }
              </style>
            </head><body>
              <div style="clip-path: circle(50%) !important; -webkit-clip-path: inset(10px)">a</div>
              <div style="color: black">b</div>
            </body></html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        var policy = new DefaultStrictPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeFalse();
        // Boundary check: backdrop-filter and my-filter must NOT emit unsupported.filter
        result.Violations.Should().NotContain(v => v.RuleId == "unsupported.filter");
        result.Violations.Should().NotContain(v => v.RuleId == "unsupported.mix-blend-mode");
        // Deduplicated: only 1 unsupported.backdrop-filter despite 2 declarations
        result.Violations.Count(v => v.RuleId == "unsupported.backdrop-filter").Should().Be(1);
        result.Violations.Should().Contain(v => v.RuleId == "unsupported.backdrop-filter" && v.RejectedValue == "blur(4px)");
        result.Violations.Should().Contain(v => v.RuleId == "unsupported.clip-path" && v.RejectedValue == "circle(50%)");
        result.Violations.Should().Contain(v => v.RuleId == "unsupported.-webkit-clip-path");
    }

    [Fact]
    public async Task DefaultStrictPolicy_NoUnsupportedVisualProps_DoesNotEmitUnsupportedViolation()
    {
        const string html = "<html><head><style>div { color: #333; padding: 4px; }</style></head><body><div>x</div></body></html>";

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        var policy = new DefaultStrictPolicy();
        PolicyValidationResult result = await policy.ValidateAsync((IPdfDocumentContext)doc).ConfigureAwait(false);

        result.Accepted.Should().BeTrue();
        result.Violations.Should().NotContain(v => v.RuleId.StartsWith("unsupported."));
    }
}
