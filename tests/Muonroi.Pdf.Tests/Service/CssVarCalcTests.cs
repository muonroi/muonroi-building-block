using System.Globalization;
using System.Text.RegularExpressions;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// CSS custom properties var() (CSS Variables 1) and math functions
/// calc()/min()/max()/clamp() (CSS Values 4 §10). Assertions read the painted
/// fill colour and rectangle geometry from the inflated content stream, so a
/// value that silently degrades (black box, auto width) fails the test.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class CssVarCalcTests
{
    private const string Red = "1.0000 0.0000 0.0000";
    private const string Blue = "0.0000 0.0000 1.0000";
    private const string Lime = "0.0000 1.0000 0.0000";
    private const string Brand = "0.0000 0.6667 0.3333"; // #0a5
    private const float Px = 0.75f;

    private static async Task<string> RenderAsync(string css, string body, bool modernLayout = false)
    {
        string html = $"<html><head><style>{css}</style></head><body>{body}</body></html>";
        (byte[] pdf, _) = modernLayout
            ? await MPdf.RenderToBytesAsync(html, configure: c => c.Policy.AllowModernLayout = true)
            : await MPdf.RenderToBytesAsync(html);
        return BoxModelLayoutTests.InflateStreams(pdf);
    }

    private static (float X, float Y, float W, float H) Rect(string content, string rgb) =>
        BoxModelLayoutTests.FillRect(content, rgb);

    [Fact]
    public async Task Var_FromRoot_InheritsToDescendant()
    {
        string content = await RenderAsync(
            ":root{--brand:#0a5}.box{width:200px;height:20px;background:var(--brand)}",
            "<div><div class='box'></div></div>");

        Rect(content, Brand).W.Should().BeApproximately(200 * Px, 0.6f);
    }

    [Fact]
    public async Task Var_OriginalRepro_GreenAndNarrowerThanFullWidth()
    {
        string content = await RenderAsync(
            ":root{--brand:#0a5}.box{width:calc(100% - 40px);background:var(--brand);color:#fff;padding:10px}"
            + "@media print{.noprint{display:none}}",
            "<div class='box'>VarCalcBox</div><div class='noprint'>KHONG-IN</div>");
        string full = await RenderAsync(
            ".box{height:20px;background:#f00}", "<div class='box'></div>");

        var rect = Rect(content, Brand);
        // calc(100% - 40px) content + 2x10px padding = full width - 20px.
        rect.W.Should().BeApproximately(Rect(full, Red).W - 20 * Px, 0.6f);
    }

    [Fact]
    public async Task Var_FallbackUsedWhenMissing()
    {
        string content = await RenderAsync(
            ".box{width:200px;height:20px;background:var(--missing, #00f)}",
            "<div class='box'></div>");

        Rect(content, Blue).W.Should().BeApproximately(200 * Px, 0.6f);
    }

    [Fact]
    public async Task Var_FallbackMayContainNestedVarAndCommas()
    {
        string content = await RenderAsync(
            ":root{--brand:#0a5}.box{width:200px;height:20px;background:var(--missing, var(--also-missing, var(--brand)))}",
            "<div class='box'></div>");

        Rect(content, Brand).W.Should().BeApproximately(200 * Px, 0.6f);
    }

    [Fact]
    public async Task Var_NestedCustomProperty()
    {
        string content = await RenderAsync(
            ":root{--a:#f00;--b:var(--a)}.box{width:200px;height:20px;background:var(--b)}",
            "<div class='box'></div>");

        Rect(content, Red).W.Should().BeApproximately(200 * Px, 0.6f);
    }

    [Fact]
    public async Task Var_CycleIsGuaranteedInvalid_FallbackApplies()
    {
        string content = await RenderAsync(
            ":root{--a:var(--b);--b:var(--a)}.box{width:200px;height:20px;background:var(--a, #0f0)}",
            "<div class='box'></div>");

        Rect(content, Lime).W.Should().BeApproximately(200 * Px, 0.6f);
    }

    [Fact]
    public async Task Var_MissingWithoutFallback_UnsetsBackground_NotBlack()
    {
        string content = await RenderAsync(
            ".box{width:200px;height:20px;background:var(--missing)}",
            "<div class='box'></div>");

        // No filled rectangle at all: background computes to transparent,
        // it must not paint the old opaque-black fallback.
        content.Should().NotMatchRegex(
            @"0\.0000 0\.0000 0\.0000 rg\s+[\d.]+ [\d.]+ [\d.]+ [\d.]+ re\s+f");
    }

    [Fact]
    public async Task Var_MissingWithoutFallback_InheritedPropertyTakesParentValue()
    {
        string content = await RenderAsync(
            "div{color:#00f}.box{color:var(--missing)}",
            "<div><p class='box'>hello</p></div>");

        BoxModelLayoutTests.TextX(content, Blue).Should().BeGreaterThan(0f);
    }

    [Fact]
    public async Task Var_CustomPropertyNamesAreCaseSensitive()
    {
        string content = await RenderAsync(
            ":root{--Brand:#f00;--brand:#00f}.box{width:200px;height:20px;background:var(--Brand)}",
            "<div class='box'></div>");

        Rect(content, Red).W.Should().BeApproximately(200 * Px, 0.6f);
    }

    [Fact]
    public async Task Var_InShorthand_ExpandsAfterSubstitution()
    {
        string withVar = await RenderAsync(
            ":root{--m:30px}.box{width:100px;height:20px;margin:var(--m);background:#f00}",
            "<div class='box'></div>");
        string plain = await RenderAsync(
            ".box{width:100px;height:20px;background:#f00}",
            "<div class='box'></div>");

        Rect(withVar, Red).X.Should().BeApproximately(Rect(plain, Red).X + 30 * Px, 0.6f);
    }

    [Fact]
    public async Task Var_InlineDefinitionAndUseOnSameElement()
    {
        string content = await RenderAsync(
            ".box{width:200px;height:20px}",
            "<div class='box' style='--brand:#0a5;background:var(--brand)'></div>");

        Rect(content, Brand).W.Should().BeApproximately(200 * Px, 0.6f);
    }

    [Fact]
    public async Task Calc_PxArithmetic()
    {
        string content = await RenderAsync(
            ".box{width:calc(100px + 50px);height:calc(10px * 2);background:#f00}",
            "<div class='box'></div>");

        var rect = Rect(content, Red);
        rect.W.Should().BeApproximately(150 * Px, 0.6f);
        rect.H.Should().BeApproximately(20 * Px, 0.6f);
    }

    [Fact]
    public async Task Calc_PercentMinusLength_Width()
    {
        string calc = await RenderAsync(
            ".box{width:calc(50% - 10px);height:20px;background:#f00}",
            "<div class='box'></div>");
        string half = await RenderAsync(
            ".box{width:50%;height:20px;background:#f00}",
            "<div class='box'></div>");

        Rect(calc, Red).W.Should().BeApproximately(Rect(half, Red).W - 10 * Px, 0.6f);
    }

    [Fact]
    public async Task Calc_InMarginAndPadding_WithPercent()
    {
        string content = await RenderAsync(
            ".box{width:100px;height:20px;margin-left:calc(10% + 10px);padding-left:calc(20px + 20px);background:#f00}",
            "<div class='box'></div>");
        string full = await RenderAsync(
            ".box{height:20px;background:#f00}", "<div class='box'></div>");
        string plain = await RenderAsync(
            ".box{width:100px;height:20px;background:#f00}", "<div class='box'></div>");

        var rect = Rect(content, Red);
        float containingWidth = Rect(full, Red).W;
        rect.X.Should().BeApproximately(
            Rect(plain, Red).X + containingWidth * 0.10f + 10 * Px, 0.6f);
        rect.W.Should().BeApproximately(140 * Px, 0.6f); // 100px content + 40px padding
    }

    [Fact]
    public async Task Calc_InMaxWidth_WithPercent()
    {
        string content = await RenderAsync(
            ".box{width:900px;max-width:calc(50% - 10px);height:20px;background:#f00}",
            "<div class='box'></div>");
        string half = await RenderAsync(
            ".box{width:50%;height:20px;background:#f00}",
            "<div class='box'></div>");

        Rect(content, Red).W.Should().BeApproximately(Rect(half, Red).W - 10 * Px, 0.6f);
    }

    [Fact]
    public async Task MinMaxClamp_FoldAtCascade()
    {
        string content = await RenderAsync(
            ".a{width:min(300px, 120px);height:20px;background:#f00}"
            + ".b{width:max(50px, 180px);height:20px;background:#00f}"
            + ".c{width:clamp(50px, 200px, 120px);height:20px;background:#0f0}",
            "<div class='a'></div><div class='b'></div><div class='c'></div>");

        Rect(content, Red).W.Should().BeApproximately(120 * Px, 0.6f);
        Rect(content, Blue).W.Should().BeApproximately(180 * Px, 0.6f);
        Rect(content, Lime).W.Should().BeApproximately(120 * Px, 0.6f);
    }

    [Fact]
    public async Task Clamp_WithPercent_ResolvesAtLayout()
    {
        string content = await RenderAsync(
            ".box{width:clamp(100px, 50%, 900px);height:20px;background:#f00}",
            "<div class='box'></div>");
        string half = await RenderAsync(
            ".box{width:50%;height:20px;background:#f00}",
            "<div class='box'></div>");

        Rect(content, Red).W.Should().BeApproximately(Rect(half, Red).W, 0.6f);
    }

    [Fact]
    public async Task Calc_InvalidType_UnsetsWidth()
    {
        string content = await RenderAsync(
            ".box{width:calc(10px * 2px);height:20px;background:#f00}",
            "<div class='box'></div>");
        string full = await RenderAsync(
            ".box{height:20px;background:#f00}", "<div class='box'></div>");

        // length * length is invalid: width becomes unset (auto = full width),
        // the literal calc text never reaches layout as a zero width.
        Rect(content, Red).W.Should().BeApproximately(Rect(full, Red).W, 0.6f);
    }

    [Fact]
    public async Task Calc_DivisionByZero_UnsetsWidth()
    {
        string content = await RenderAsync(
            ".box{width:calc(100px / 0);height:20px;background:#f00}",
            "<div class='box'></div>");
        string full = await RenderAsync(
            ".box{height:20px;background:#f00}", "<div class='box'></div>");

        Rect(content, Red).W.Should().BeApproximately(Rect(full, Red).W, 0.6f);
    }

    [Fact]
    public async Task Calc_EmUsesElementFontSize()
    {
        string content = await RenderAsync(
            ".box{font-size:20px;width:calc(5em + 10px);height:20px;background:#f00}",
            "<div class='box'></div>");

        Rect(content, Red).W.Should().BeApproximately(110 * Px, 0.6f);
    }

    [Fact]
    public async Task Calc_InFlexBasisAndGap_WithPercent()
    {
        string content = await RenderAsync(
            ".row{display:flex;gap:calc(10% + 0px)}"
            + ".a{flex-basis:calc(25% - 10px);height:20px;background:#f00}"
            + ".b{flex-basis:100px;height:20px;background:#00f}",
            "<div class='row'><div class='a'></div><div class='b'></div></div>",
            modernLayout: true);
        string full = await RenderAsync(
            ".box{height:20px;background:#f00}", "<div class='box'></div>");

        float containingWidth = Rect(full, Red).W;
        var a = Rect(content, Red);
        var b = Rect(content, Blue);
        a.W.Should().BeApproximately(containingWidth * 0.25f - 10 * Px, 1.5f);
        (b.X - (a.X + a.W)).Should().BeApproximately(containingWidth * 0.10f, 1.5f);
    }

    [Fact]
    public async Task UnparseableBackgroundColor_IsTransparent_NotBlack()
    {
        string content = await RenderAsync(
            ".box{width:200px;height:20px;background:oklch(0.7 0.1 200)}",
            "<div class='box'></div>");

        content.Should().NotMatchRegex(
            @"0\.0000 0\.0000 0\.0000 rg\s+[\d.]+ [\d.]+ [\d.]+ [\d.]+ re\s+f");
    }

    [Fact]
    public async Task Var_DeepNestingDoesNotHang()
    {
        // Self-referential chain through fallbacks must terminate as invalid.
        string content = await RenderAsync(
            ":root{--a:var(--a, var(--a, var(--a, #f00)))}"
            + ".box{width:200px;height:20px;background:var(--a)}",
            "<div class='box'></div>");

        Rect(content, Red).W.Should().BeApproximately(200 * Px, 0.6f);
    }
}
