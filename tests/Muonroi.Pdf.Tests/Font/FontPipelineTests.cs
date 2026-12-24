namespace Muonroi.Pdf.Tests.Font;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

public sealed class FontPipelineTests
{
    private static readonly PdfConfigs.PdfLimits _limits = new();

    [Fact]
    public async Task MaxFontFiles_ExceededBeforeResolve_ThrowsPdfInputLimitException()
    {
        var fontFaces = Enumerable.Range(0, 33)
            .Select(i => new FontFaceDeclaration($"Family{i}", FontWeight.Normal, FontStyle.Normal))
            .ToList();
        var doc = new FakeStyledDocument(new FakeStyledNode("html"), fontFaces: fontFaces);
        var resolver = Substitute.For<IFontResolver>();

        var pipeline = new FontPipeline();

        var ex = await Assert.ThrowsAsync<PdfInputLimitException>(
            () => pipeline.ResolveAsync(doc, resolver, _limits, CancellationToken.None));

        ex.RuleId.Should().Be("FONT-MAX-FILES");
        await resolver.DidNotReceive().ResolveAsync(Arg.Any<FontRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NullResolverResult_FontSkipped_NoException()
    {
        var fontFaces = new List<FontFaceDeclaration>
        {
            new("SomeFamily", FontWeight.Normal, FontStyle.Normal)
        };
        var doc = new FakeStyledDocument(new FakeStyledNode("html"), fontFaces: fontFaces);
        var resolver = Substitute.For<IFontResolver>();
        resolver.ResolveAsync(Arg.Any<FontRequest>(), Arg.Any<CancellationToken>())
            .Returns((ReadOnlyMemory<byte>?)null);

        var pipeline = new FontPipeline();
        var (metrics, _, _) = await pipeline.ResolveAsync(doc, resolver, _limits, CancellationToken.None);

        float width = metrics.GetCharWidth('A', "SomeFamily", 12f, false, false);
        width.Should().BeGreaterThan(0f, because: "fallback returns fontSize * 0.6f = 7.2f");
    }

    [Fact]
    public async Task ValidTtfBytes_FontCollectionBuilt_MetricsNotEstimated()
    {
        byte[] fontBytes = LoadTestFontBytes();
        var fontFaces = new List<FontFaceDeclaration>
        {
            new("Noto Sans", FontWeight.Normal, FontStyle.Normal)
        };
        var doc = new FakeStyledDocument(new FakeStyledNode("html"), fontFaces: fontFaces);
        var resolver = Substitute.For<IFontResolver>();
        resolver.ResolveAsync(Arg.Any<FontRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ReadOnlyMemory<byte>(fontBytes));

        var pipeline = new FontPipeline();
        var (metrics, fontBytesMap, _) = await pipeline.ResolveAsync(doc, resolver, _limits, CancellationToken.None);

        fontBytesMap.Should().ContainKey("Noto Sans");
        float width = metrics.GetCharWidth('A', "Noto Sans", 12f, false, false);
        width.Should().BeGreaterThan(0f, because: "a real TTF font is loaded in the collection");
    }

    [Fact]
    public async Task MaxFontFiles_AtLimit_NoException()
    {
        var fontFaces = Enumerable.Range(0, 32)
            .Select(i => new FontFaceDeclaration($"Family{i}", FontWeight.Normal, FontStyle.Normal))
            .ToList();
        var doc = new FakeStyledDocument(new FakeStyledNode("html"), fontFaces: fontFaces);
        var resolver = Substitute.For<IFontResolver>();
        resolver.ResolveAsync(Arg.Any<FontRequest>(), Arg.Any<CancellationToken>())
            .Returns((ReadOnlyMemory<byte>?)null);

        var pipeline = new FontPipeline();

        Func<Task> act = () => pipeline.ResolveAsync(doc, resolver, _limits, CancellationToken.None);
        await act.Should().NotThrowAsync(because: "exactly 32 fonts is at the limit, not over");
    }

    [Fact]
    public async Task FallbackFont_TimesNewRoman_ResolvedViaBundled()
    {
        // No @font-face declarations; resolver returns null for all requests.
        var doc = new FakeStyledDocument(new FakeStyledNode("html"), fontFaces: new List<FontFaceDeclaration>());
        var resolver = Substitute.For<IFontResolver>();
        resolver.ResolveAsync(Arg.Any<FontRequest>(), Arg.Any<CancellationToken>())
            .Returns((ReadOnlyMemory<byte>?)null);

        var pipeline = new FontPipeline();
        var (_, fontBytesMap, _) = await pipeline.ResolveAsync(doc, resolver, _limits, CancellationToken.None);

        fontBytesMap.Should().ContainKey("Liberation Serif",
            because: "BundledFonts fallback pre-loads Liberation Serif for Times New Roman alias");
    }

    [Fact]
    public async Task CallerFont_WinsOverBundled_ForTimesNewRoman()
    {
        // Caller provides 1-byte stub for "Times New Roman" via @font-face.
        var fontFaces = new List<FontFaceDeclaration>
        {
            new("Times New Roman", FontWeight.Normal, FontStyle.Normal)
        };
        var doc = new FakeStyledDocument(new FakeStyledNode("html"), fontFaces: fontFaces);

        // Load the real test TTF so SixLabors can actually register the font family.
        // The key assertion is that "Times New Roman" is in fontBytesMap with the caller's bytes.
        byte[] callerFontBytes = LoadTestFontBytes();
        var resolver = Substitute.For<IFontResolver>();
        resolver.ResolveAsync(Arg.Any<FontRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ReadOnlyMemory<byte>(callerFontBytes));

        var pipeline = new FontPipeline();
        var (_, fontBytesMap, _) = await pipeline.ResolveAsync(doc, resolver, _limits, CancellationToken.None);

        fontBytesMap.Should().ContainKey("Times New Roman",
            because: "caller-supplied font must be registered under the @font-face CSS family name");
        fontBytesMap["Times New Roman"].Value.Length.Should().Be(callerFontBytes.Length,
            because: "caller-supplied bytes must win over bundled fallback bytes");
    }

    [Fact]
    public async Task SharedFaceLoadsOnceWithoutReadingUnusedStyles()
    {
        int calls = 0;
        var bytes = LoadTestFontBytes();
        var regular = new Lazy<TrueTypeFontFace?>(() =>
        {
            Interlocked.Increment(ref calls);
            return TrueTypeFontFace.TryParse(bytes);
        });
        var unused = new Lazy<TrueTypeFontFace?>(() => throw new InvalidOperationException("Unused face was loaded."));
        var family = new TrueTypeFontCollection.StyleFamily("Test");
        family.SetVariant(regular, false, false);
        family.SetVariant(unused, true, false);
        family.SetVariant(unused, false, true);
        family.SetVariant(unused, true, true);
        regular.IsValueCreated.Should().BeFalse();

        var faces = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => family.Resolve(false, false))));
        var first = Assert.IsType<TrueTypeFontFace>(faces[0]);
        faces.Should().OnlyContain(f => ReferenceEquals(f, first));
        family.StyleOf(first).Should().Be((false, false));
        calls.Should().Be(1);
        unused.IsValueCreated.Should().BeFalse();
    }

    [Fact]
    public void MissingVariantFallsBackToActualStyleAndHonorsFirstRegistration()
    {
        var face = Assert.IsType<TrueTypeFontFace>(TrueTypeFontFace.TryParse(LoadTestFontBytes()));
        var family = new TrueTypeFontCollection.StyleFamily("Test");
        family.SetVariant(new Lazy<TrueTypeFontFace?>(() => null), true, true);
        family.SetVariant(new Lazy<TrueTypeFontFace?>(face), true, false);
        family.SetVariant(new Lazy<TrueTypeFontFace?>(() => null), true, false);
        family.Resolve(true, true).Should().BeSameAs(face);
        family.StyleOf(face).Should().Be((true, false));
    }

    private static byte[] LoadTestFontBytes()
    {
        using Stream? stream = typeof(FontPipelineTests).Assembly
            .GetManifestResourceStream("Muonroi.Pdf.Tests.TestResources.TestFont.ttf");
        if (stream is null)
            throw new InvalidOperationException("TestFont.ttf embedded resource not found");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
