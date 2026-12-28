namespace Muonroi.Pdf.Governance.Tests.Cascade;

public sealed class CascadeResolverAndCssRuleSetTests
{
    private static async Task<IStyledDocument> ParseAndCascadeAsync(string html, string? userCss = null)
    {
        var parser = new AngleSharpHtmlParser();
        IParsedDocument parsed = await parser.ParseAsync(html).ConfigureAwait(false);
        var engine = new AngleSharpCascadeEngine();
        return await engine.CascadeAsync(parsed, userCss).ConfigureAwait(false);
    }

    private static IStyledNode FindById(IStyledNode root, string id)
    {
        if (root.GetAttribute("id") == id)
            return root;
        foreach (IStyledNode child in root.Children)
        {
            IStyledNode? found = TryFindById(child, id);
            if (found is not null)
                return found;
        }
        throw new InvalidOperationException($"Element with id '{id}' not found.");
    }

    private static IStyledNode? TryFindById(IStyledNode node, string id)
    {
        if (node.GetAttribute("id") == id)
            return node;
        foreach (IStyledNode child in node.Children)
        {
            IStyledNode? found = TryFindById(child, id);
            if (found is not null)
                return found;
        }
        return null;
    }

    [Fact]
    public async Task RepeatedInlineStylesShareComputedValuesButNotNodesOrContent()
    {
        var doc = await ParseAndCascadeAsync("""
            <html><body><section id="forms"><div style="color:red;padding:8px">A</div><div style="color:red;padding:8px">B</div><div style="color:blue;padding:8px">C</div></section></body></html>
            """, "div { font-size: 12px }");
        var forms = FindById(doc.Root, "forms").Children;
        forms[0].Style.Should().BeSameAs(forms[1].Style);
        forms[0].Children[0].Style.Should().BeSameAs(forms[1].Children[0].Style);
        forms[0].Children[0].Should().NotBeSameAs(forms[1].Children[0]);
        forms[1].Children[0].TextContent.Should().Be("B");
        forms[1].Style.GetValue("padding-left").Should().Be("8px");
        forms[1].Children[0].Style.GetValue("padding-left").Should().BeNull();
        forms[1].Children[0].Style.GetValue("color").Should().Be("red");
        forms[2].Children[0].Style.GetValue("color").Should().Be("blue");
    }

    [Fact]
    public async Task StyleOnlyCachePreservesLinkDefaultsAndStructuralSelectors()
    {
        const string html = """
            <html><body><div id="links"><a style="color:red">A</a><a style="color:red" href="#b">B</a><a style="color:red">C</a></div></body></html>
            """;
        var plain = FindById((await ParseAndCascadeAsync(html)).Root, "links").Children;
        plain[0].Style.GetValue("text-decoration").Should().BeNull();
        plain[1].Style.GetValue("text-decoration").Should().Be("underline");
        plain[2].Style.GetValue("text-decoration").Should().BeNull();

        var contextual = FindById((await ParseAndCascadeAsync(html, "a:first-child {font-size:26px} a {font-size:12px}")).Root, "links").Children;
        contextual[0].Style.GetValue("font-size").Should().Be("26px");
        contextual[2].Style.GetValue("font-size").Should().Be("12px");
    }

    [Fact]
    public async Task TagStyleReuse_KeepsSeparateParentAndInlineValues()
    {
        var doc = await ParseAndCascadeAsync("""
            <html><body>
              <div id="a" style="color:red"><span>A</span><span>B</span><span style="color:green">C</span></div>
              <div id="b" style="color:blue"><span>D</span></div>
            </body></html>
            """, "span {font-size: 12px}");
        var a = FindById(doc.Root, "a");
        var b = FindById(doc.Root, "b");
        a.Children.Should().BeSameAs(a.Children);
        a.Children[0].Style.GetValue("color").Should().Be("red");
        a.Children[1].Style.GetValue("color").Should().Be("red");
        a.Children[2].Style.GetValue("color").Should().Be("green");
        b.Children[0].Style.GetValue("color").Should().Be("blue");
        b.Children[0].Children[0].Style.GetValue("color").Should().Be("blue");
        a.Children[0].Style.GetValue("font-size").Should().Be("12px");
    }

    [Fact]
    public async Task StructuralSelectorsAndUserStyleSheets_StayDocumentLocal()
    {
        const string html = "<html><body><div id='t'><span>A</span><span>B</span></div></body></html>";
        var first = await ParseAndCascadeAsync(html, "span {color:red} span:first-child {color:green}");
        var second = await ParseAndCascadeAsync(html, "span {color:blue}");
        var one = FindById(first.Root, "t");
        var two = FindById(second.Root, "t");
        one.Children[0].Style.GetValue("color").Should().Be("green");
        one.Children[1].Style.GetValue("color").Should().Be("red");
        two.Children[0].Style.GetValue("color").Should().Be("blue");
        two.Children[1].Style.GetValue("color").Should().Be("blue");
        one.Children[1].Style.GetValue("color").Should().Be("red");
    }

    [Fact]
    public async Task TagStyleLimit_FallsBackWithoutReusingAnotherParent()
    {
        string html = "<html><body>" + string.Concat(System.Linq.Enumerable.Range(1, 150).Select(i =>
            $"<div id='row{i}' style='font-size:{i}px'><span>value</span></div>")) + "</body></html>";
        var doc = await ParseAndCascadeAsync(html);
        for (int i = 1; i <= 150; i++)
        {
            var span = FindById(doc.Root, $"row{i}").Children[0];
            span.Style.GetValue("font-size").Should().Be($"{i}px");
        }
    }

    [Fact]
    public async Task Cascade_SpecificitySourceOrderAndImportantPrecedence()
    {
        const string css = """
            /* leading comment */
            p { color: red; font-size: 10px !important; }
            .cls { color: green; }
            #target { color: blue; }
            p.cls { color: orange; }
            p { font-size: 20px; }
            """;
        const string html = $"<html><head><style>{css}</style></head><body><p id='target' class='cls'>text</p></body></html>";

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        IStyledNode target = FindById(doc.Root, "target");

        // #target has highest specificity for color
        target.Style.GetValue("color").Should().Be("blue");
        // !important beats later non-important rule
        target.Style.GetValue("font-size").Should().Be("10px");
    }

    [Fact]
    public async Task Cascade_InlineStyleOverlay_NormalImportantAndMalformed()
    {
        const string css = """
            #el { color: blue; margin-top: 10px !important; padding-left: 5px; }
            """;
        const string html =
            $"<html><head><style>{css}</style></head><body>" +
            "<div id='el' style='; bad-no-colon; :no-prop; empty:; color: red; margin-top: 30px !important; padding-left: 12px'>x</div>" +
            "<div id='ws' style='   '>y</div>" +
            "</body></html>";

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);
        IStyledNode el = FindById(doc.Root, "el");

        el.Style.GetValue("color").Should().Be("red");
        el.Style.GetValue("margin-top").Should().Be("30px");
        el.Style.GetValue("padding-left").Should().Be("12px");

        IStyledNode ws = FindById(doc.Root, "ws");
        ws.Style.GetValue("display").Should().Be("block");
    }

    [Fact]
    public async Task Cascade_ShorthandExpansions_BorderMarginPaddingBackgroundFontTextDecoration()
    {
        const string html = """
            <html><head><style></style></head><body>
              <div id="b-none" style="border: none;"></div>
              <div id="b-zero" style="border: 0;"></div>
              <div id="b-hidden" style="border: hidden;"></div>
              <div id="b-full" style="border: 2px solid #112233; border-top-color: red;"></div>
              <div id="b-sides" style="border-top: none; border-right: 0; border-bottom: hidden; border-left: thin dashed green;"></div>
              <div id="b-units" style="border-top: medium dotted #aaa; border-right: thick double #bbb; border-bottom: 1pt groove #ccc; border-left: 2mm ridge #ddd;"></div>
              <div id="b-units2" style="border-top: 1cm inset #111; border-bottom: 1em outset #222; border-left: 1rem solid #333; border-right: 0 solid #444;"></div>
              <div id="m1" style="margin: 10px;"></div>
              <div id="m2" style="margin: 10px 20px;"></div>
              <div id="m3" style="margin: 10px 20px 30px;"></div>
              <div id="m4" style="margin: 1px 2px 3px 4px; padding: 5px 6px 7px 8px;"></div>
              <div id="bg-color" style="background: #abcdef;"></div>
              <div id="bg-grad" style="background: linear-gradient(to right, red, blue);"></div>
              <div id="bg-url" style="background: url(img.png);"></div>
              <div id="font1" style="font: italic small-caps bold 12px/18px Arial, Helvetica;"></div>
              <div id="font2" style="font: normal 700 14pt Georgia;"></div>
              <div id="td" style="text-decoration: UNDERLINE;"></div>
            </body></html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);

        IStyledNode bNone = FindById(doc.Root, "b-none");
        bNone.Style.GetValue("border-top-width").Should().Be("0");
        bNone.Style.GetValue("border-top-style").Should().Be("none");

        IStyledNode bZero = FindById(doc.Root, "b-zero");
        bZero.Style.GetValue("border-left-style").Should().Be("none");

        IStyledNode bHidden = FindById(doc.Root, "b-hidden");
        bHidden.Style.GetValue("border-bottom-style").Should().Be("none");

        IStyledNode bFull = FindById(doc.Root, "b-full");
        bFull.Style.GetValue("border-top-color").Should().Be("red"); // longhand wins
        bFull.Style.GetValue("border-right-color").Should().Be("#112233");
        bFull.Style.GetValue("border-bottom-width").Should().Be("2px");
        bFull.Style.GetValue("border-left-style").Should().Be("solid");

        IStyledNode bSides = FindById(doc.Root, "b-sides");
        bSides.Style.GetValue("border-top-style").Should().Be("none");
        bSides.Style.GetValue("border-right-width").Should().Be("0");
        bSides.Style.GetValue("border-bottom-style").Should().Be("none");
        bSides.Style.GetValue("border-left-width").Should().Be("thin");
        bSides.Style.GetValue("border-left-style").Should().Be("dashed");
        bSides.Style.GetValue("border-left-color").Should().Be("green");

        IStyledNode bUnits = FindById(doc.Root, "b-units");
        bUnits.Style.GetValue("border-top-width").Should().Be("medium");
        bUnits.Style.GetValue("border-right-width").Should().Be("thick");
        bUnits.Style.GetValue("border-bottom-width").Should().Be("1pt");
        bUnits.Style.GetValue("border-left-width").Should().Be("2mm");

        IStyledNode bUnits2 = FindById(doc.Root, "b-units2");
        bUnits2.Style.GetValue("border-top-width").Should().Be("1cm");
        bUnits2.Style.GetValue("border-bottom-width").Should().Be("16px"); // 1em resolved
        bUnits2.Style.GetValue("border-left-width").Should().Be("16px"); // 1rem resolved

        FindById(doc.Root, "m1").Style.GetValue("margin-left").Should().Be("10px");
        FindById(doc.Root, "m2").Style.GetValue("margin-bottom").Should().Be("10px");
        FindById(doc.Root, "m2").Style.GetValue("margin-right").Should().Be("20px");
        FindById(doc.Root, "m3").Style.GetValue("margin-bottom").Should().Be("30px");
        FindById(doc.Root, "m4").Style.GetValue("margin-left").Should().Be("4px");
        FindById(doc.Root, "m4").Style.GetValue("padding-right").Should().Be("6px");

        FindById(doc.Root, "bg-color").Style.GetValue("background-color").Should().Be("#abcdef");
        FindById(doc.Root, "bg-grad").Style.GetValue("background-image").Should().Contain("linear-gradient");
        FindById(doc.Root, "bg-url").Style.GetValue("background-color").Should().BeNull();

        IStyledNode font1 = FindById(doc.Root, "font1");
        font1.Style.GetValue("font-style").Should().Be("italic");
        font1.Style.GetValue("font-weight").Should().Be("bold");
        font1.Style.GetValue("font-size").Should().Be("12px");
        font1.Style.GetValue("line-height").Should().Be("18px");
        font1.Style.GetValue("font-family").Should().Be("Arial, Helvetica", because: "the shorthand expansion preserves the family stack for fallback itemization");

        IStyledNode font2 = FindById(doc.Root, "font2");
        font2.Style.GetValue("font-weight").Should().Be("700");
        font2.Style.GetValue("font-size").Should().Be("14pt");

        FindById(doc.Root, "td").Style.GetValue("text-decoration").Should().Be("underline");
    }

    [Fact]
    public async Task Cascade_UaDefaults_AllHtml5ElementCategories()
    {
        const string html = """
            <html>
              <head><title>T</title><style>/* empty */</style></head>
              <body id="body">
                <h1 id="h1">H1</h1><h2 id="h2">H2</h2><h3 id="h3">H3</h3>
                <h4 id="h4">H4</h4><h5 id="h5">H5</h5><h6 id="h6">H6</h6>
                <p id="p">Para</p>
                <b id="b">B</b><strong id="strong">S</strong>
                <i id="i">I</i><em id="em">E</em><u id="u">U</u>
                <a id="a-href" href="https://example.com">link</a>
                <a id="a-plain">nohref</a>
                <span id="span">sp</span>
                <hr id="hr" />
                <ul id="ul"><li id="li">item</li></ul>
                <ol id="ol"><li>item</li></ol>
                <blockquote id="bq">quote</blockquote>
                <table id="tbl">
                  <caption id="cap">Cap</caption>
                  <thead id="thead"><tr id="tr"><th id="th">H</th></tr></thead>
                  <tbody id="tbody"><tr><td id="td">D</td></tr></tbody>
                  <tfoot id="tfoot"><tr><td>F</td></tr></tfoot>
                </table>
                <custom-tag id="custom">x</custom-tag>
              </body>
            </html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);

        // Head and style get display:none
        IStyledNode head = doc.Root.Children.Single(c => c.LocalName == "head");
        head.Style.GetValue("display").Should().Be("none");

        // Body gets default 8px margins
        IStyledNode body = FindById(doc.Root, "body");
        body.Style.GetValue("margin-top").Should().Be("8px");
        body.Style.GetValue("margin-left").Should().Be("8px");

        // Headings
        FindById(doc.Root, "h1").Style.GetValue("font-weight").Should().Be("bold");
        FindById(doc.Root, "h1").Style.GetValue("font-size").Should().Be("32px");
        FindById(doc.Root, "h2").Style.GetValue("font-size").Should().Be("24px");
        FindById(doc.Root, "h3").Style.GetValue("font-size").Should().Be("18.72px");
        FindById(doc.Root, "h4").Style.GetValue("font-size").Should().Be("16px");
        FindById(doc.Root, "h5").Style.GetValue("font-size").Should().Be("13.28px");
        FindById(doc.Root, "h6").Style.GetValue("font-size").Should().Be("12px");

        // Inline semantics
        FindById(doc.Root, "b").Style.GetValue("font-weight").Should().Be("bold");
        FindById(doc.Root, "strong").Style.GetValue("font-weight").Should().Be("bold");
        FindById(doc.Root, "i").Style.GetValue("font-style").Should().Be("italic");
        FindById(doc.Root, "em").Style.GetValue("font-style").Should().Be("italic");
        FindById(doc.Root, "u").Style.GetValue("text-decoration").Should().Be("underline");
        FindById(doc.Root, "a-href").Style.GetValue("text-decoration").Should().Be("underline");
        FindById(doc.Root, "a-plain").Style.GetValue("text-decoration").Should().BeNull();
        FindById(doc.Root, "span").Style.GetValue("display").Should().Be("inline");
        FindById(doc.Root, "hr").Style.GetValue("display").Should().Be("block");

        // Lists and blockquote
        // HTML UA stylesheet: lists indent with padding-inline-start, not margin, so an author
        // `ul{padding-left:20px}` replaces the indent instead of adding to it.
        FindById(doc.Root, "ul").Style.GetValue("padding-left").Should().Be("40px");
        FindById(doc.Root, "ul").Style.GetValue("margin-left").Should().BeNull();
        FindById(doc.Root, "ol").Style.GetValue("list-style-type").Should().Be("decimal");
        FindById(doc.Root, "li").Style.GetValue("display").Should().Be("block");
        FindById(doc.Root, "bq").Style.GetValue("margin-right").Should().Be("40px");

        // Table elements
        FindById(doc.Root, "tbl").Style.GetValue("display").Should().Be("table");
        FindById(doc.Root, "tbl").Style.GetValue("border-spacing").Should().Be("2px");
        FindById(doc.Root, "cap").Style.GetValue("display").Should().Be("table-caption");
        FindById(doc.Root, "thead").Style.GetValue("display").Should().Be("table-header-group");
        FindById(doc.Root, "tbody").Style.GetValue("display").Should().Be("table-row-group");
        FindById(doc.Root, "tfoot").Style.GetValue("display").Should().Be("table-footer-group");
        FindById(doc.Root, "tr").Style.GetValue("display").Should().Be("table-row");
        FindById(doc.Root, "th").Style.GetValue("display").Should().Be("table-cell");
        FindById(doc.Root, "th").Style.GetValue("font-weight").Should().Be("bold");
        FindById(doc.Root, "th").Style.GetValue("text-align").Should().Be("center");
        FindById(doc.Root, "td").Style.GetValue("display").Should().Be("table-cell");
        FindById(doc.Root, "custom").Style.GetValue("display").Should().BeNull();
    }

    [Fact]
    public async Task Cascade_InheritanceAndUnitResolution_AllUnitTypes()
    {
        const string html = """
            <html><head></head><body style="margin: 0;">
              <div id="parent" style="color: navy; font-family: Arial; padding-left: 10px;">
                <span id="child-inherit">c</span>
                <span id="child-override" style="color: green;">o</span>
              </div>
              <div id="u-px" style="font-size: 20px; width: 2em; height: 2rem; margin-top: 50%;"></div>
              <div id="u-pt" style="font-size: 12pt; width: 1em;"></div>
              <div id="u-em" style="font-size: 2em; width: 1em;"></div>
              <div id="u-rem" style="font-size: 1.5rem; width: 1em;"></div>
              <div id="u-mm" style="font-size: 10mm; width: 1em;"></div>
              <div id="u-cm" style="font-size: 1cm; width: 1em;"></div>
              <div id="u-pct" style="font-size: 150%; width: 1em;"></div>
              <div id="u-auto" style="font-size: auto; width: 1em;"></div>
              <div id="u-normal" style="font-size: normal; width: 1em;"></div>
              <div id="u-bare" style="font-size: 10; width: 2em;"></div>
              <div id="u-bad" style="font-size: badpx; width: badem; height: badrem;"></div>
              <div id="u-bad-units" style="font-size: badpt;"></div>
              <div id="u-bad-mm" style="font-size: badmm;"></div>
              <div id="u-bad-cm" style="font-size: badcm;"></div>
              <div id="u-bad-em" style="font-size: badem;"></div>
              <div id="u-bad-rem" style="font-size: badrem;"></div>
              <div id="u-bad-bare" style="font-size: unknown;"></div>
            </body></html>
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);

        IStyledNode childInherit = FindById(doc.Root, "child-inherit");
        childInherit.Style.GetValue("color").Should().Be("navy");
        childInherit.Style.GetValue("font-family").Should().Be("Arial");
        childInherit.Style.GetValue("padding-left").Should().BeNull(); // non-inherited

        FindById(doc.Root, "child-override").Style.GetValue("color").Should().Be("green");

        IStyledNode uPx = FindById(doc.Root, "u-px");
        uPx.Style.GetValue("width").Should().Be("40px");
        uPx.Style.GetValue("height").Should().Be("32px");
        uPx.Style.GetValue("margin-top").Should().Be("50%");

        FindById(doc.Root, "u-pt").Style.GetValue("width").Should().Be("16px"); // 12pt * 4/3 = 16px
        FindById(doc.Root, "u-em").Style.GetValue("width").Should().Be("32px"); // 2 * 16 = 32px
        FindById(doc.Root, "u-rem").Style.GetValue("width").Should().Be("24px"); // 1.5 * 16 = 24px
        FindById(doc.Root, "u-mm").Style.GetValue("width").Should().Be("37.795px");
        FindById(doc.Root, "u-cm").Style.GetValue("width").Should().Be("37.795px");
        FindById(doc.Root, "u-pct").Style.GetValue("width").Should().Be("16px"); // fallback root 16
        FindById(doc.Root, "u-auto").Style.GetValue("width").Should().Be("16px");
        FindById(doc.Root, "u-normal").Style.GetValue("width").Should().Be("16px");
        FindById(doc.Root, "u-bare").Style.GetValue("width").Should().Be("20px");

        IStyledNode uBad = FindById(doc.Root, "u-bad");
        uBad.Style.GetValue("width").Should().Be("badem");
        uBad.Style.GetValue("height").Should().Be("badrem");

        // Trigger resolution of the bad-unit nodes so every ParseLengthToPx branch executes
        FindById(doc.Root, "u-bad-units").Style.GetValue("font-size").Should().Be("badpt");
        FindById(doc.Root, "u-bad-mm").Style.GetValue("font-size").Should().Be("badmm");
        FindById(doc.Root, "u-bad-cm").Style.GetValue("font-size").Should().Be("badcm");
        FindById(doc.Root, "u-bad-em").Style.GetValue("font-size").Should().Be("badem");
        FindById(doc.Root, "u-bad-rem").Style.GetValue("font-size").Should().Be("badrem");
        FindById(doc.Root, "u-bad-bare").Style.GetValue("font-size").Should().Be("unknown");
    }

    [Fact]
    public async Task CssRuleSet_RawSupplementalParser_GroupedSelectorsAtRulesCommentsAndSpecificity()
    {
        const string css = """
            /* block comment */
            @charset "utf-8";
            @media print { .nested { color: gray; } }
            @page { margin: 10mm; }
            .a, .b {
                word-break: break-word;
                overflow-wrap: anywhere !important;
                baddecl;
                word-wrap: ;
                hyphens: !important;
                color: #111;
            }
            .a {
                word-break: keep-all;
                white-space: nowrap;
            }
            *, #main, div.cls[data-k="1,2"]:first-child, span::before, div > p + em ~ strong {
                text-overflow: ellipsis;
                color: #222;
            }
            """;

        const string html =
            $"<html><head><style>   </style><style>{css}</style></head><body>" +
            "<div id='elA' class='a'>A</div>" +
            "<div id='elB' class='b'>B</div>" +
            "<div id='main' class='cls' data-k='1,2'>M</div>" +
            "</body></html>";

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);

        IStyledNode elA = FindById(doc.Root, "elA");
        // CSSOM retains word-break: keep-all in the later .a rule, which wins by source order
        elA.Style.GetValue("word-break").Should().Be("keep-all");
        elA.Style.GetValue("overflow-wrap").Should().Be("anywhere");
        elA.Style.GetValue("white-space").Should().Be("nowrap");

        // CR-01 isolation: .a's second rule must NOT leak white-space into .b
        IStyledNode elB = FindById(doc.Root, "elB");
        elB.Style.GetValue("word-break").Should().Be("break-word");
        elB.Style.GetValue("white-space").Should().BeNull();

        IStyledNode main = FindById(doc.Root, "main");
        main.Style.GetValue("text-overflow").Should().Be("ellipsis");
    }

    [Fact]
    public async Task CssRuleSet_RawParser_UnclosedCommentAndUnclosedBlock_DoesNotThrow()
    {
        const string css1 = "/* unclosed comment";
        const string css2 = "@media print { .x { color: red;";
        const string css3 = ".y { word-break: break-all";
        const string css4 = "{ color: red; }";

        IStyledDocument d1 = await ParseAndCascadeAsync($"<html><head><style>{css1}</style></head><body><div class='x'></div></body></html>").ConfigureAwait(false);
        IStyledDocument d2 = await ParseAndCascadeAsync($"<html><head><style>{css2}</style></head><body><div class='x'></div></body></html>").ConfigureAwait(false);
        IStyledDocument d3 = await ParseAndCascadeAsync($"<html><head><style>{css3}</style></head><body><div class='y'></div></body></html>").ConfigureAwait(false);
        IStyledDocument d4 = await ParseAndCascadeAsync($"<html><head><style>{css4}</style></head><body><div class='y'></div></body></html>").ConfigureAwait(false);

        d1.Root.Children.Should().NotBeEmpty();
        d2.Root.Children.Should().NotBeEmpty();
        d3.Root.Children.Should().NotBeEmpty();
        d4.Root.Children.Should().NotBeEmpty();
    }
}
