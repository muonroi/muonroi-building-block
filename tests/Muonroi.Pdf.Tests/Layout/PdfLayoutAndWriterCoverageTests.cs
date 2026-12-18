namespace Muonroi.Pdf.Tests.Layout;

/// <summary>
/// Targeted unit tests for <see cref="BoxTreeBuilder"/>, <see cref="BlockLayoutEngine"/>,
/// and <see cref="OwnedPdfWriter"/> exercising CSS transforms, flex shorthands, break/opacity/radius
/// properties, float-right collision re-layout, absolute-position offset units, PNG row filter
/// reconstruction, named/hex/rgb/rgba colors, Latin-1 fallback text escaping, and background-image rendering.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class PdfLayoutAndWriterCoverageTests
{
    // ── BoxTreeBuilder: transforms, flex shorthands, breaks, opacity, radius, bg ─

    [Fact]
    public void BoxTreeBuilder_ParsesBreakBorderRadiusOpacityBackgroundAndFlexShorthands()
    {
        byte[] png = PngFixtureBuilder.Gray8();
        string dataUri = $"data:image/png;base64,{Convert.ToBase64String(png)}";

        var root = new FakeStyledNode("body");
        root.ChildList.AddRange([
            new FakeStyledNode("div", styles: new Dictionary<string, string>
            {
                ["break-before"] = "page",
                ["break-after"] = "avoid",
                ["break-inside"] = "avoid-page",
                ["border-radius"] = "8px 4px",
                ["opacity"] = "0.75",
                ["background-image"] = $" url('{dataUri}')"
            }),
            new FakeStyledNode("div", styles: new Dictionary<string, string>
            {
                ["break-before"] = "avoid",
                ["break-after"] = "right",
                ["border-top-left-radius"] = "6px",
                ["background"] = "linear-gradient(red, blue)"
            }),
            new FakeStyledNode("div", styles: new Dictionary<string, string> { ["display"] = "flex" }),
        ]);

        var flexContainer = (FakeStyledNode)root.ChildList[2];
        flexContainer.ChildList.AddRange([
            new FakeStyledNode("div", styles: new Dictionary<string, string> { ["flex"] = "none" }),
            new FakeStyledNode("div", styles: new Dictionary<string, string> { ["flex"] = "auto" }),
            new FakeStyledNode("div", styles: new Dictionary<string, string> { ["flex"] = "initial" }),
            new FakeStyledNode("div", styles: new Dictionary<string, string> { ["flex"] = "120px" }),
            new FakeStyledNode("div", styles: new Dictionary<string, string> { ["flex"] = "2 3" }),
            new FakeStyledNode("div", styles: new Dictionary<string, string> { ["flex"] = "2 80px" }),
        ]);

        var builder = new BoxTreeBuilder();
        BoxNode tree = builder.Build(root);

        BoxNode first = tree.Children[0];
        first.PageBreakBefore.Should().Be("always");
        first.PageBreakAfter.Should().Be("avoid");
        first.PageBreakInside.Should().Be("avoid");
        first.BorderRadius.Should().BeGreaterThan(0f);
        first.Opacity.Should().BeApproximately(0.75f, 0.001f);
        first.BackgroundImageSrc.Should().Be(dataUri);

        BoxNode second = tree.Children[1];
        second.PageBreakBefore.Should().Be("avoid");
        second.PageBreakAfter.Should().Be("always");
        second.BorderRadius.Should().BeGreaterThan(0f);
        second.BackgroundGradient.Should().NotBeNull();

        BoxNode flex = tree.Children[2];
        flex.Children.Should().HaveCount(6);
        flex.Children[0].FlexGrow.Should().Be(0f);
        flex.Children[0].FlexShrink.Should().Be(0f);
        flex.Children[1].FlexGrow.Should().Be(1f);
        flex.Children[2].FlexShrink.Should().Be(1f);
        flex.Children[3].FlexBasisRaw.Should().Be("120px");
        flex.Children[4].FlexGrow.Should().Be(2f);
        flex.Children[4].FlexShrink.Should().Be(3f);
        flex.Children[5].FlexGrow.Should().Be(2f);
        flex.Children[5].FlexBasisRaw.Should().Be("80px");
    }

    [Theory]
    [InlineData("translateX(10px) translateY(5px)", true)]
    [InlineData("scaleX(2) scaleY(0.5)", true)]
    [InlineData("scale(1.5, 2.0)", true)]
    [InlineData("skew(10deg, 5deg)", true)]
    [InlineData("skewX(15deg) skewY(20deg)", true)]
    [InlineData("matrix(1, 0, 0, 1, 5, 10)", true)]
    [InlineData("rotate(100grad)", true)]
    [InlineData("rotate(0.25turn)", true)]
    [InlineData("rotate(1.57rad)", true)]
    [InlineData("rotate(45)", true)]
    [InlineData("rotate(bad)", false)]
    [InlineData("matrix(1, 2)", false)]
    [InlineData("matrix(a, 0, 0, 1, 0, 0)", false)]
    [InlineData("matrix(1, a, 0, 1, 0, 0)", false)]
    [InlineData("matrix(1, 0, a, 1, 0, 0)", false)]
    [InlineData("matrix(1, 0, 0, a, 0, 0)", false)]
    [InlineData("matrix(1, 0, 0, 1, a, 0)", false)]
    [InlineData("matrix(1, 0, 0, 1, 0, a)", false)]
    [InlineData("translateX(bad)", false)]
    [InlineData("translateY(bad)", false)]
    [InlineData("scaleX(bad)", false)]
    [InlineData("scaleY(bad)", false)]
    [InlineData("skew(bad)", false)]
    [InlineData("skew(10deg, bad)", false)]
    [InlineData("skewX(bad)", false)]
    [InlineData("skewY(bad)", false)]
    [InlineData("unknownFn(10)", false)]
    public void BoxTreeBuilder_ParsesAllCssTransformFunctionsAndAngles(string transformCss, bool expectValid)
    {
        var root = new FakeStyledNode("body");
        root.ChildList.Add(new FakeStyledNode("div", styles: new Dictionary<string, string>
        {
            ["transform"] = transformCss
        }));

        BoxNode tree = new BoxTreeBuilder().Build(root);
        BoxNode child = tree.Children[0];

        if (expectValid)
        {
            child.HasTransform.Should().BeTrue();
            child.TransformGroup.Should().NotBeNull();
        }
        else
        {
            child.HasTransform.Should().BeFalse();
        }
    }

    // ── BlockLayoutEngine: abs-pos auto height + units + right-float remeasure ─

    [Fact]
    public void BlockLayoutEngine_HandlesAbsoluteAutoHeight_AllOffsetUnits_AndRightFloatCollision()
    {
        var engine = new BlockLayoutEngine();
        var ctx = new LayoutContext
        {
            PageWidth = 400f,
            PageHeight = 600f,
            AvailableWidth = 200f,
            CurrentY = 0f
        };

        // 1. position:relative container with position:absolute children exercising auto height + pt/mm/%/px/bare/invalid offsets
        var relContainer = new BlockBox
        {
            Position = "relative",
            Width = 200f,
            Height = 150f,
        };

        var absAutoHeight = new BlockBox
        {
            Position = "absolute",
            Width = 80f,
            Height = 0f, // triggers auto-height layout branch
            TopRaw = "10pt",
            LeftRaw = "5mm",
        };
        absAutoHeight.Children.Add(new InlineBox { Text = "Auto height abs", FontSize = 10f });

        var absUnits = new BlockBox
        {
            Position = "absolute",
            Width = 50f,
            Height = 20f,
            TopRaw = "bad%",
            RightRaw = "12", // bare number
        };

        var absInvalidUnits = new BlockBox
        {
            Position = "absolute",
            Width = 50f,
            Height = 20f,
            TopRaw = "badpt",
            LeftRaw = "badmm",
        };

        var absInvalidPx = new BlockBox
        {
            Position = "absolute",
            Width = 50f,
            Height = 20f,
            TopRaw = "badpx",
            LeftRaw = "bogus",
        };

        relContainer.Children.Add(absAutoHeight);
        relContainer.Children.Add(absUnits);
        relContainer.Children.Add(absInvalidUnits);
        relContainer.Children.Add(absInvalidPx);

        // 2. Two right floats whose combined width > AvailableWidth (200) -> second collides and re-measures at solvedY > savedY
        var floatRight1 = new BlockBox { FloatValue = "right", Width = 140f, Height = 30f };
        floatRight1.Children.Add(new InlineBox { Text = "FR1", FontSize = 10f });

        var floatRight2 = new BlockBox { FloatValue = "right", Width = 140f, Height = 25f };
        floatRight2.Children.Add(new InlineBox { Text = "FR2", FontSize = 10f });

        var outer = new BlockBox { Width = 200f };
        outer.Children.Add(relContainer);
        outer.Children.Add(floatRight1);
        outer.Children.Add(floatRight2);

        var output = new List<PositionedElement>();
        float totalHeight = engine.Layout(outer, ctx, output, pageIndex: 0);

        totalHeight.Should().BeGreaterThan(0f);
        output.Should().Contain(e => e.Source == absAutoHeight && e.Position.Height > 0f);
        output.Should().Contain(e => e.Source == floatRight2);
    }

    // ── OwnedPdfWriter: PNG filters 0-4 + invalid, named/hex/rgb/rgba colors, Latin1 & URI escaping, bg-image ─

    [Fact]
    public async Task OwnedPdfWriter_CoversPngFilters_AllColorFormats_Latin1AndUriEscaping_AndBackgroundImage()
    {
        // 1. Build an 8-bit RGB PNG with all 5 row filter types (0=None, 1=Sub, 2=Up, 3=Average, 4=Paeth with all 3 predictor branches)
        byte[] allFiltersPng = BuildAllFiltersRgbPng();
        const string bgSrc = "bg-all-filters.png";

        BundledFonts.TryGetFallback("Arial", FontWeight.Normal, Muonroi.Pdf.Abstractions.FontStyle.Normal, out ReadOnlyMemory<byte> arialBytes, out _).Should().BeTrue();
        var cpToNewGid = new Dictionary<int, ushort>
        {
            ['L'] = 1, ['i'] = 2, ['n'] = 3, ['k'] = 4
        };
        var embeddedFont = new EmbeddedFontInfo(
            "Arial",
            FontWeight.Normal,
            Muonroi.Pdf.Abstractions.FontStyle.Normal,
            arialBytes,
            new HashSet<int>(cpToNewGid.Keys),
            new Dictionary<ushort, ushort> { [1] = 1, [2] = 2, [3] = 3, [4] = 4 },
            new ushort[] { 0, 1, 2, 3, 4 },
            cpToNewGid);

        var pageList = new PositionedPageList
        {
            EmbeddedFonts = [embeddedFont],
            Images = new Dictionary<string, DecodedImage>
            {
                [bgSrc] = new DecodedImage(3, 5, allFiltersPng, "image/png")
            }
        };

        var page = new PositionedPage { PageIndex = 0 };

        // Background-image element (hits OwnedPdfWriter background-image XObject path + all 5 PNG filters)
        page.Elements.Add(new PositionedElement
        {
            Source = new BlockBox { BackgroundImageSrc = bgSrc },
            Position = new Rect(10, 10, 30, 50),
            PageIndex = 0
        });

        // Link with parens and backslash (hits EscapePdfString) + unmapped glyph fallback ("0000")
        page.Elements.Add(new PositionedElement
        {
            Source = new InlineBox { Text = "Link!", FontFamily = "Arial", FontSize = 12f, Color = "navy", LinkHref = "https://example.com/(a)\\b" },
            RenderedText = "Link!",
            Position = new Rect(10, 90, 60, 14),
            PageIndex = 0
        });
        var linkAnnot = new LinkAnnotation("https://example.com/(a)\\b", 10, 90, 60, 14, 0);
        linkAnnot.PageIndex.Should().Be(0);
        page.LinkAnnotations.Add(linkAnnot);
        page.LinkAnnotations.Add(new LinkAnnotation("javascript:alert(1)", 10, 105, 60, 14, 0));

        // Exercise every named color, short hex, invalid short hex, rgb, invalid rgb, rgba, invalid rgba, unknown
        string[] colors =
        [
            "black", "white", "red", "green", "blue", "gray", "grey", "yellow", "teal", "navy",
            "maroon", "purple", "olive", "silver", "lime", "aqua", "cyan", "fuchsia", "magenta", "orange",
            "#abc", "#zzz", "rgb(10, 20, 30)", "rgb(10, 20)", "rgb(x, y, z)", "rgb(10,20,30",
            "rgba(10, 20, 30, 0.5)", "rgba(10, 20)", "rgba(x, y, z, 1)", "rgba(10,20,30",
            "not-a-color", ""
        ];

        float y = 110f;
        foreach (string color in colors)
        {
            page.Elements.Add(new PositionedElement
            {
                Source = new BlockBox { BackgroundColor = color },
                Position = new Rect(10, y, 20, 5),
                PageIndex = 0
            });
            y += 6f;
        }

        pageList.Pages.Add(page);

        var writer = new OwnedPdfWriter();
        using var ms = new MemoryStream();
        long bytesWritten = await writer.WriteAsync(pageList, new PdfRenderOptions(), ms, CancellationToken.None);

        bytesWritten.Should().BeGreaterThan(0);
        string pdf = Encoding.Latin1.GetString(ms.ToArray());
        pdf.Should().Contain("/FlateDecode");
        pdf.Should().Contain(@"https://example.com/\(a\)\\b");

        // 2. Unsupported PNG filter type (5) -> PdfFormatException("IMAGE-FORMAT")
        byte[] badFilterPng = BuildBadFilterPng();
        var badPageList = new PositionedPageList
        {
            EmbeddedFonts = [],
            Images = new Dictionary<string, DecodedImage>
            {
                ["bad.png"] = new DecodedImage(1, 1, badFilterPng, "image/png")
            }
        };
        var badPage = new PositionedPage { PageIndex = 0 };
        badPage.Elements.Add(new PositionedElement
        {
            Source = new ReplacedBox { Src = "bad.png", NaturalWidth = 1, NaturalHeight = 1 },
            Position = new Rect(0, 0, 10, 10),
            PageIndex = 0
        });
        badPageList.Pages.Add(badPage);

        using var badMs = new MemoryStream();
        Func<Task> badAct = () => writer.WriteAsync(badPageList, new PdfRenderOptions(), badMs, CancellationToken.None).AsTask();
        await badAct.Should().ThrowAsync<PdfFormatException>();

        // 3. Missing font GID map throws fail-loud PdfFormatException("FONT-GID-MAP-MISSING")
        var missingFontPageList = new PositionedPageList { EmbeddedFonts = [] };
        var missingFontPage = new PositionedPage { PageIndex = 0 };
        missingFontPage.Elements.Add(new PositionedElement
        {
            Source = new InlineBox { Text = "NoFont", FontFamily = "MissingFont", FontSize = 12f },
            RenderedText = "NoFont",
            Position = new Rect(10, 10, 50, 14),
            PageIndex = 0
        });
        missingFontPageList.Pages.Add(missingFontPage);
        using var missingMs = new MemoryStream();
        Func<Task> missingAct = () => writer.WriteAsync(missingFontPageList, new PdfRenderOptions(), missingMs, CancellationToken.None).AsTask();
        await missingAct.Should().ThrowAsync<PdfFormatException>().Where(e => e.RuleId == "FONT-GID-MAP-MISSING");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static byte[] BuildAllFiltersRgbPng()
    {
        const int width = 3;
        const int height = 5;
        int stride = width * 3;
        byte[][] rows =
        [
            [10, 20, 30, 40, 50, 60, 70, 80, 90],
            [15, 25, 35, 55, 65, 75, 100, 110, 120],
            [20, 30, 40, 60, 70, 80, 110, 120, 130],
            [30, 40, 50, 80, 90, 100, 140, 150, 160],
            [30, 10, 200, 220, 10, 5, 50, 200, 10],
        ];

        using var filtered = new MemoryStream();
        byte[] prev = new byte[stride];
        for (int y = 0; y < height; y++)
        {
            byte filter = (byte)y;
            filtered.WriteByte(filter);
            byte[] row = rows[y];
            for (int i = 0; i < stride; i++)
            {
                int a = i >= 3 ? row[i - 3] : 0;
                int b = prev[i];
                int c = i >= 3 ? prev[i - 3] : 0;
                byte pred = filter switch
                {
                    0 => 0,
                    1 => (byte)a,
                    2 => (byte)b,
                    3 => (byte)((a + b) / 2),
                    4 => (byte)Paeth(a, b, c),
                    _ => 0
                };
                filtered.WriteByte((byte)(row[i] - pred));
            }
            prev = row;
        }

        return BuildPng(width, height, filtered.ToArray());
    }

    private static byte[] BuildBadFilterPng() => BuildPng(1, 1, [5, 10, 20, 30]);

    private static byte[] BuildPng(int width, int height, byte[] filteredScanlines)
    {
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB

        byte[] idat;
        using (var zms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zms, CompressionMode.Compress, leaveOpen: true))
                zlib.Write(filteredScanlines);
            idat = zms.ToArray();
        }

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(ms, "IHDR", ihdr);
        WriteChunk(ms, "IDAT", idat);
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream ms, string type, byte[] data)
    {
        byte[] len = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        ms.Write(len);
        ms.Write(Encoding.ASCII.GetBytes(type));
        ms.Write(data);
        ms.Write([0, 0, 0, 0]);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        if (pb <= pc) return b;
        return c;
    }
}
